using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using NXOpen;
using NXOpen.Annotations;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

/// <summary>UG11 F11 adapter for explicit Sketch curve/dimension reference conversion (prepare/execute/verify/rollback).</summary>
public sealed partial class M2OpenModelAdapter
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    : IM3SketchReferenceConversionOperationAdapter, IM3SketchReferenceConversionWriteAvailability
#endif
{
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    private const double Ug11RefConvAngleTol = 1.0e-7;
    private const double Ug11RefConvGeomAbsTolMm = 1.0e-8;
    private const double Ug11RefConvGeomRelTol = 1.0e-10;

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

    private sealed class Ug11RefConvFeatureState
    {
        internal Feature Feature;
        internal string Tag;
        internal string Id;
        internal string Type;
        internal bool Suppressed;
        internal List<string> ParentTags;
        internal List<string> ChildTags;
        internal List<string> BodyTags;
        internal List<string> ExpressionNames;
        internal string Signature;
    }

    private sealed class Ug11SketchReferenceConversionLiveState
    {
        internal Dictionary<string, object> Capture;
        internal Dictionary<string, object> SemanticTree;
        internal Dictionary<string, object> SemanticNormalizedTree;
        internal Dictionary<string, double?> Volumes;
        internal List<object> FullGeometry;
        internal Dictionary<string, Dictionary<string, object>> Geometry;
        internal Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> Constraints;
        internal Dictionary<string, string> Frames;
        internal Dictionary<string, int> ReferenceStates;
        internal string DimensionAssociations;
        internal string SourceAssociations;
        internal List<object> SourceAssociationsTree;
        internal Dictionary<string, string> BodySignatures;
        internal List<string> FeatureOrderTags;
        internal Dictionary<string, Ug11RefConvFeatureState> FeatureStates;
        internal string FeatureInventory;
        internal string FeatureInventoryNormalized;
        internal string History;
        internal string HistoryNormalized;
        internal string Expressions;
        internal string ExpressionsNormalized;
        internal Dictionary<string, Dictionary<string, object>> CurveInventory;
        internal Dictionary<string, List<string>> HelperTags;
        internal bool Dirty;
        internal string ActiveSketchTag;
        internal Dictionary<string, object> Solver;
        internal List<object> ContourCandidates;
        internal string ContourCandidatesText;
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
        internal Point3d SketchOrigin;
        internal Vector3d SketchXAxis;
        internal Vector3d SketchYAxis;
        internal Vector3d SketchNormal;
        internal List<Ug11SketchReferenceConversionObjectState> Objects;
        internal NXObject[] ChangedNativeInputs;
        internal string[] ChangedNativeInputTags;
        internal Dictionary<string, object> SemanticBeforeTree;
        internal Dictionary<string, object> SemanticBeforeNormalizedTree;
        internal Dictionary<string, object> SemanticSnapshotBefore;
        internal Dictionary<string, double?> VolumesBefore;
        internal List<object> FullGeometryBefore;
        internal Dictionary<string, Dictionary<string, object>> GeometryBefore;
        internal Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> ConstraintsBefore;
        internal Dictionary<string, string> FramesBefore;
        internal Dictionary<string, int> ReferenceStatesBefore;
        internal string DimensionAssociationsBefore;
        internal string SourceAssociationsBefore;
        internal List<object> SourceAssociationsTreeBefore;
        internal Dictionary<string, string> BodySignaturesBefore;
        internal List<string> FeatureOrderTagsBefore;
        internal Dictionary<string, Ug11RefConvFeatureState> FeatureStatesBefore;
        internal string FeatureInventoryBefore;
        internal string FeatureInventoryBeforeNormalized;
        internal string HistoryBefore;
        internal string HistoryBeforeNormalized;
        internal string ExpressionsBefore;
        internal string ExpressionsBeforeNormalized;
        internal Dictionary<string, Dictionary<string, object>> CurveInventoryBefore;
        internal Dictionary<string, List<string>> HelperTagsBefore;
        internal HashSet<Tag> ObjectTagsBefore;
        internal bool DirtyBefore;
        internal string ActiveSketchTagBefore;
        internal Dictionary<string, object> SolverBeforePrepare;
        internal List<object> ContourCandidatesBefore;
        internal string ContourCandidatesBeforeText;
        internal Dictionary<string, object> SolverBefore;
        internal Dictionary<string, object> SolverCalculatedAfter;
        internal Dictionary<string, object> SolverAfter;
        internal bool DirtyAfter;
        internal bool DirtyAfterCaptured;
        internal Dictionary<string, object> SemanticAfterTree;
        internal Dictionary<string, object> SemanticAfterNormalizedTree;
        internal Dictionary<string, double?> VolumesAfter;
        internal List<object> FullGeometryAfter;
        internal Dictionary<string, Dictionary<string, object>> GeometryAfter;
        internal Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> ConstraintsAfter;
        internal Dictionary<string, string> FramesAfter;
        internal Dictionary<string, int> ReferenceStatesAfter;
        internal string DimensionAssociationsAfter;
        internal string SourceAssociationsAfter;
        internal List<object> SourceAssociationsTreeAfter;
        internal Dictionary<string, string> BodySignaturesAfter;
        internal List<string> FeatureOrderTagsAfter;
        internal Dictionary<string, Ug11RefConvFeatureState> FeatureStatesAfter;
        internal string FeatureInventoryAfter;
        internal string FeatureInventoryAfterNormalized;
        internal string HistoryAfter;
        internal string HistoryAfterNormalized;
        internal string ExpressionsAfter;
        internal string ExpressionsAfterNormalized;
        internal Dictionary<string, Dictionary<string, object>> CurveInventoryAfter;
        internal Dictionary<string, List<string>> HelperTagsAfter;
        internal List<object> ContourCandidatesAfter;
        internal string ContourCandidatesAfterText;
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

        internal bool HasPendingAlertRestore()
        {
            return UpdateFailureReportChanged || InterruptOnWarningChanged ||
                InterruptOnErrorChanged || DisplayAlertsOnWarningsChanged ||
                DisplayAlertsOnInformationChanged;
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
        UI ui = UI.GetUI();
        return ui == null ? null : ui.UserInterfacePreferences;
    }

    private static bool RestoreUg11RefConvSessionPrefsBestEffort(Session session,
        Ug11RefConvPreferenceGuard guard, Dictionary<string, object> evidence,
        string prefix, out Exception firstException)
    {
        firstException = null;
        if (guard == null) return true;
        if (guard.SessionAutoDimChanged)
        {
            try
            {
                if (session != null && session.Preferences != null && session.Preferences.Sketch != null)
                {
                    session.Preferences.Sketch.ContinuousAutoDimensioning = guard.OrigSessionAutoDim;
                    if (session.Preferences.Sketch.ContinuousAutoDimensioning == guard.OrigSessionAutoDim)
                        guard.SessionAutoDimChanged = false;
                }
            }
            catch (Exception ex)
            {
                if (firstException == null) firstException = ex;
                if (evidence != null)
                {
                    evidence[prefix + "_session_auto_dim_exception_type"] = ex.GetType().FullName;
                    evidence[prefix + "_session_auto_dim_exception_message"] = Ug11RefConvSafeMessage(ex);
                }
            }
        }
        if (guard.UpdateFailureReportChanged)
        {
            try
            {
                if (session != null && session.Preferences != null && session.Preferences.Modeling != null)
                {
                    session.Preferences.Modeling.UpdateFailureReportPreference = guard.OrigUpdateFailureReport;
                    if (session.Preferences.Modeling.UpdateFailureReportPreference == guard.OrigUpdateFailureReport)
                        guard.UpdateFailureReportChanged = false;
                }
            }
            catch (Exception ex)
            {
                if (firstException == null) firstException = ex;
                if (evidence != null)
                {
                    evidence[prefix + "_update_failure_report_exception_type"] = ex.GetType().FullName;
                    evidence[prefix + "_update_failure_report_exception_message"] = Ug11RefConvSafeMessage(ex);
                }
            }
        }
        if (guard.InterruptOnWarningChanged)
        {
            try
            {
                if (session != null && session.Preferences != null && session.Preferences.Modeling != null)
                {
                    session.Preferences.Modeling.InterruptUpdateOnWarning = guard.OrigInterruptOnWarning;
                    if (session.Preferences.Modeling.InterruptUpdateOnWarning == guard.OrigInterruptOnWarning)
                        guard.InterruptOnWarningChanged = false;
                }
            }
            catch (Exception ex)
            {
                if (firstException == null) firstException = ex;
                if (evidence != null)
                {
                    evidence[prefix + "_interrupt_on_warning_exception_type"] = ex.GetType().FullName;
                    evidence[prefix + "_interrupt_on_warning_exception_message"] = Ug11RefConvSafeMessage(ex);
                }
            }
        }
        if (guard.InterruptOnErrorChanged)
        {
            try
            {
                if (session != null && session.Preferences != null && session.Preferences.Modeling != null)
                {
                    session.Preferences.Modeling.InterruptUpdateOnError = guard.OrigInterruptOnError;
                    if (session.Preferences.Modeling.InterruptUpdateOnError == guard.OrigInterruptOnError)
                        guard.InterruptOnErrorChanged = false;
                }
            }
            catch (Exception ex)
            {
                if (firstException == null) firstException = ex;
                if (evidence != null)
                {
                    evidence[prefix + "_interrupt_on_error_exception_type"] = ex.GetType().FullName;
                    evidence[prefix + "_interrupt_on_error_exception_message"] = Ug11RefConvSafeMessage(ex);
                }
            }
        }
        if (guard.DisplayAlertsOnWarningsChanged)
        {
            try
            {
                NXOpen.Preferences.SessionUserInterfaceUI uiPrefs = TryGetUg11RefConvUiPrefs(session);
                if (uiPrefs != null)
                {
                    uiPrefs.DisplayAlertsOnWarnings = guard.OrigDisplayAlertsOnWarnings;
                    if (uiPrefs.DisplayAlertsOnWarnings == guard.OrigDisplayAlertsOnWarnings)
                        guard.DisplayAlertsOnWarningsChanged = false;
                }
            }
            catch (Exception ex)
            {
                if (firstException == null) firstException = ex;
                if (evidence != null)
                {
                    evidence[prefix + "_display_alerts_warnings_exception_type"] = ex.GetType().FullName;
                    evidence[prefix + "_display_alerts_warnings_exception_message"] = Ug11RefConvSafeMessage(ex);
                }
            }
        }
        if (guard.DisplayAlertsOnInformationChanged)
        {
            try
            {
                NXOpen.Preferences.SessionUserInterfaceUI uiPrefs = TryGetUg11RefConvUiPrefs(session);
                if (uiPrefs != null)
                {
                    uiPrefs.DisplayAlertsOnInformation = guard.OrigDisplayAlertsOnInformation;
                    if (uiPrefs.DisplayAlertsOnInformation == guard.OrigDisplayAlertsOnInformation)
                        guard.DisplayAlertsOnInformationChanged = false;
                }
            }
            catch (Exception ex)
            {
                if (firstException == null) firstException = ex;
                if (evidence != null)
                {
                    evidence[prefix + "_display_alerts_information_exception_type"] = ex.GetType().FullName;
                    evidence[prefix + "_display_alerts_information_exception_message"] = Ug11RefConvSafeMessage(ex);
                }
            }
        }
        return !guard.HasPendingSessionRestore();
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
            State state = Ug11PrepareState(binding, request.RevisionId, out captured);

            Part part = state.Part;
            Sketch sketch = Ug11P2ReadSupport.FindSketch(part, request.SketchId);
            if (sketch == null || sketch.IsOccurrence || sketch.OwningPart == null || sketch.OwningPart.Tag != part.Tag ||
                sketch.Feature == null || sketch.Feature.IsOccurrence ||
                sketch.Feature.OwningPart == null || sketch.Feature.OwningPart.Tag != part.Tag)
                throw new M2ModelException("UNSUPPORTED_SKETCH_HISTORY",
                    "F11 target must be a native Sketch feature owned by the bound Work Part");
            string sketchId = Ug11P2ReadSupport.RequiredJournalId(sketch, "reference conversion Sketch");
            if (!String.Equals(sketchId, request.SketchId, StringComparison.Ordinal))
                throw new M2ModelException("SKETCH_TARGET_MISMATCH",
                    "resolved Sketch JournalIdentifier differs from sketch_id");
            string featureId = Ug11P2ReadSupport.RequiredJournalId(sketch.Feature, "reference conversion Sketch feature");

            Point3d sketchOrigin;
            Vector3d sketchXAxis, sketchYAxis, sketchNormal;
            Dictionary<string, object> targetSketchFrame = BuildUg11RefConvSketchFrame(sketch,
                out sketchOrigin, out sketchXAxis, out sketchYAxis, out sketchNormal);

            UFSession uf = UFSession.GetUFSession();
            if (uf == null)
                throw new M2ModelException("MODEL_READ_FAILED", "UF session is unavailable during F11 preparation");

            Dictionary<string, int> referenceStatesBefore = CaptureAllUg11OffsetReferenceStates(part, uf);
            List<Ug11SketchReferenceConversionObjectState> objects = ResolveUg11SketchReferenceConversionObjects(
                part, sketch, uf, request.ObjectIds, request.TargetState, referenceStatesBefore);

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

            Ug11SketchReferenceConversionLiveState live = CaptureUg11RefConvLiveState(
                binding, state, sketch, captured, uf, objects);
            HashSet<Tag> objectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(part, uf);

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
                SketchOrigin = sketchOrigin,
                SketchXAxis = sketchXAxis,
                SketchYAxis = sketchYAxis,
                SketchNormal = sketchNormal,
                Objects = objects,
                ChangedNativeInputs = changedInputs.ToArray(),
                ChangedNativeInputTags = changedInputTags.ToArray(),
                SemanticBeforeTree = live.SemanticTree,
                SemanticBeforeNormalizedTree = live.SemanticNormalizedTree,
                SemanticSnapshotBefore = Ug11RefConvDeepClone(captured) as Dictionary<string, object>,
                VolumesBefore = live.Volumes,
                FullGeometryBefore = live.FullGeometry,
                GeometryBefore = live.Geometry,
                ConstraintsBefore = live.Constraints,
                FramesBefore = live.Frames,
                ReferenceStatesBefore = live.ReferenceStates,
                DimensionAssociationsBefore = live.DimensionAssociations,
                SourceAssociationsBefore = live.SourceAssociations,
                SourceAssociationsTreeBefore = live.SourceAssociationsTree,
                BodySignaturesBefore = live.BodySignatures,
                FeatureOrderTagsBefore = live.FeatureOrderTags,
                FeatureStatesBefore = live.FeatureStates,
                FeatureInventoryBefore = live.FeatureInventory,
                FeatureInventoryBeforeNormalized = live.FeatureInventoryNormalized,
                HistoryBefore = live.History,
                HistoryBeforeNormalized = live.HistoryNormalized,
                ExpressionsBefore = live.Expressions,
                ExpressionsBeforeNormalized = live.ExpressionsNormalized,
                CurveInventoryBefore = live.CurveInventory,
                HelperTagsBefore = live.HelperTags,
                ObjectTagsBefore = objectTagsBefore,
                DirtyBefore = live.Dirty,
                ActiveSketchTagBefore = live.ActiveSketchTag,
                SolverBeforePrepare = live.Solver,
                ContourCandidatesBefore = live.ContourCandidates,
                ContourCandidatesBeforeText = live.ContourCandidatesText,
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
            publicView["contour_candidates_before"] = live.ContourCandidates;
            publicView["contour_candidate_basis"] = "UF reference status Active only; this is not NX Section/profile validation";
            publicView["contour_validation"] = "NOT_EVALUATED";
            publicView["solver_prepare"] = live.Solver;
            publicView["target_sketch_frame"] = targetSketchFrame;
            publicView["baseline_geometry_count"] = live.Geometry.Count;
            publicView["baseline_constraint_count"] = CountUg11OffsetConstraints(live.Constraints);
            publicView["baseline_reference_curve_count"] = live.ReferenceStates.Count;
            publicView["baseline_feature_count"] = live.FeatureStates.Count;
            publicView["baseline_body_count"] = live.BodySignatures.Count;
            publicView["dirty_before"] = live.Dirty;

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
            return Ug11CornerExec("UNCHANGED", binding == null ? null : binding.RevisionId, null,
                "INVALID_PLAN", "F11 plan does not contain retained UG11 adapter state");

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return Ug11CornerExec("UNCHANGED", binding == null ? null : binding.RevisionId, null, ex.Code, ex.Message);
        }

        string bindingReason = null;
        if (!Object.ReferenceEquals(state, plan.Owner) || !Object.ReferenceEquals(binding, plan.Binding) ||
            binding.IsReadOnly ||
            (binding.ArtifactScope != "saved_independent_copy" && binding.ArtifactScope != "current_work_part") ||
            !IsBindingCurrent(binding, out bindingReason))
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null,
                "STALE_BINDING", bindingReason ?? "UG11 model binding is no longer current");
        if (plan.Applied || !String.Equals(plan.RevisionId, prepared.RevisionId, StringComparison.Ordinal))
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null,
                "STALE_PLAN", "F11 plan is stale or has already been applied");
        if (!String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null,
                "STALE_REVISION", "F11 plan revision differs from the current binding revision");

        UFSession uf = UFSession.GetUFSession();
        if (uf == null)
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null,
                "MODEL_READ_FAILED", "UF session is unavailable before F11 execution");

        bool dirtyBeforePrecheck;
        try { dirtyBeforePrecheck = uf.Part.IsModified(state.Part.Tag); }
        catch (Exception ex)
        {
            return Ug11CornerExec("UNKNOWN", binding.RevisionId, null, "M3_ANALYSIS_STATE_UNKNOWN",
                "UG11 F11 execute precondition read could not confirm part modified state (" + ex.GetType().Name + ")");
        }

        Ug11RefConvPreferenceGuard prefGuard = new Ug11RefConvPreferenceGuard();
        M3ExecutionResult precheckResult = null;
        try
        {
            Ug11WriteScope.Validate(state.Session, state.Part);
            if (state.Session.ActiveSketch != null)
            {
                precheckResult = Ug11CornerExec("UNCHANGED", binding.RevisionId, null,
                    "NX_BUSY", "a Sketch is active in UG11 before F11 execution");
            }
            else
            {
                Sketch currentSketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
                if (currentSketch == null || !String.Equals(currentSketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal) ||
                    currentSketch.Feature == null ||
                    !String.Equals(currentSketch.Feature.Tag.ToString(), plan.FeatureTag, StringComparison.Ordinal) ||
                    !String.Equals(Ug11P2ReadSupport.RequiredJournalId(currentSketch.Feature, "F11 Sketch feature"),
                        plan.FeatureId, StringComparison.Ordinal))
                {
                    precheckResult = Ug11CornerExec("UNCHANGED", binding.RevisionId, null,
                        "STALE_PLAN", "target Sketch or feature identity changed after F11 preparation");
                }
                else
                {
                    Dictionary<string, object> currentCapture = Capture(binding, state);
                    if (!String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
                    {
                        precheckResult = Ug11CornerExec("UNCHANGED", binding.RevisionId, null,
                            "STALE_REVISION", "model revision changed after F11 preparation");
                    }
                    else
                    {
                        Ug11SketchReferenceConversionLiveState current = CaptureUg11RefConvLiveState(
                            binding, state, currentSketch, currentCapture, uf, plan.Objects);
                        Dictionary<string, object> preconditionEvidence;
                        string staleCode;
                        if (!Ug11RefConvMatchesPrepare(plan, current, out preconditionEvidence, out staleCode))
                        {
                            precheckResult = Ug11CornerExec("UNCHANGED", binding.RevisionId, preconditionEvidence,
                                staleCode, "F11 model state changed after reference conversion preparation");
                        }
                        else
                        {
                            List<Ug11SketchReferenceConversionObjectState> currentObjects = ResolveUg11SketchReferenceConversionObjects(
                                state.Part, currentSketch, uf, plan.Request.ObjectIds, plan.TargetState, current.ReferenceStates);
                            if (!Ug11RefConvObjectIdentitiesMatch(plan.Objects, currentObjects, true))
                            {
                                precheckResult = Ug11CornerExec("UNCHANGED", binding.RevisionId, null,
                                    "STALE_PLAN", "selected F11 object identity or state changed after preparation");
                            }
                            else
                            {
                                if (state.Session.Preferences == null || state.Session.Preferences.Sketch == null)
                                    throw new M2ModelException("MODEL_READ_FAILED",
                                        "UG11 Session Sketch preferences are unavailable before F11 execution");
                                if (state.Session.Preferences.Modeling == null)
                                    throw new M2ModelException("MODEL_READ_FAILED",
                                        "UG11 Session Modeling preferences are unavailable before F11 execution");
                                if (currentSketch.Preferences == null)
                                    throw new M2ModelException("MODEL_READ_FAILED",
                                        "UG11 target Sketch preferences are unavailable before F11 execution");
                                prefGuard.OrigSessionAutoDim = state.Session.Preferences.Sketch.ContinuousAutoDimensioning;
                                prefGuard.OrigSketchAutoDim = currentSketch.Preferences.ContinuousAutoDimensioningSetting;
                                prefGuard.OrigUpdateFailureReport = state.Session.Preferences.Modeling.UpdateFailureReportPreference;
                                prefGuard.OrigInterruptOnWarning = state.Session.Preferences.Modeling.InterruptUpdateOnWarning;
                                prefGuard.OrigInterruptOnError = state.Session.Preferences.Modeling.InterruptUpdateOnError;
                                NXOpen.Preferences.SessionUserInterfaceUI uiPrefsBefore = TryGetUg11RefConvUiPrefs(state.Session);
                                if (uiPrefsBefore != null)
                                {
                                    prefGuard.HasUiAlertPrefs = true;
                                    prefGuard.OrigDisplayAlertsOnWarnings = uiPrefsBefore.DisplayAlertsOnWarnings;
                                    prefGuard.OrigDisplayAlertsOnInformation = uiPrefsBefore.DisplayAlertsOnInformation;
                                }

                                plan.Sketch = currentSketch;
                                List<NXObject> refreshedInputs = new List<NXObject>();
                                foreach (Ug11SketchReferenceConversionObjectState item in currentObjects)
                                    if (item.WillChange) refreshedInputs.Add(item.NativeObject);
                                plan.ChangedNativeInputs = refreshedInputs.ToArray();
                                plan.ObjectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf);
                            }
                        }
                    }
                }
            }
        }
        catch (M2ModelException ex)
        {
            if (String.Equals(ex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
                precheckResult = Ug11CornerExec("UNKNOWN", binding.RevisionId, null, ex.Code, ex.Message);
            else
                precheckResult = Ug11CornerExec("UNCHANGED", binding.RevisionId, null, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            precheckResult = Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "MODEL_READ_FAILED",
                "could not revalidate F11 preconditions (" + ex.GetType().Name + ")");
        }

        bool dirtyAfterPrecheck;
        try { dirtyAfterPrecheck = uf.Part.IsModified(state.Part.Tag); }
        catch (Exception)
        {
            return Ug11CornerExec("UNKNOWN", binding.RevisionId, null, "M3_ANALYSIS_STATE_UNKNOWN",
                "UG11 F11 execute precondition read altered or could not confirm part modified state");
        }
        if (dirtyAfterPrecheck != dirtyBeforePrecheck)
            return Ug11CornerExec("UNKNOWN", binding.RevisionId, null, "M3_ANALYSIS_STATE_UNKNOWN",
                "UG11 F11 execute precondition read altered or could not confirm part modified state");
        if (precheckResult != null) return precheckResult;

        Session.UndoMarkId mark;
        try { mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible, "UG11 F11 sketch reference conversion"); }
        catch (Exception ex)
        {
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "UNDO_MARK_FAILED",
                "could not create a UG11 F11 undo mark (" + ex.GetType().Name + ")");
        }

        bool sketchActivated = false;
        bool retainMark = true;
        plan.NativeOperationEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        plan.NativeOperationEvidence["native_operation_called"] = false;
        plan.NativeOperationEvidence["select_all_project_feature_curves"] = false;
        plan.NativeOperationEvidence["calculate_status_called"] = false;
        plan.NativeOperationEvidence["work_region_scope_before_conversion"] = "UG11_API_UNAVAILABLE";
        plan.NativeOperationEvidence["work_region_scope_after_conversion"] = "UG11_API_UNAVAILABLE";
        plan.NativeOperationEvidence["session_continuous_auto_dimensioning_before"] = prefGuard.OrigSessionAutoDim;
        plan.NativeOperationEvidence["sketch_continuous_auto_dimensioning_before"] = prefGuard.OrigSketchAutoDim;
        plan.NativeOperationEvidence["continuous_auto_dimensioning_suppressed"] = false;
        plan.NativeOperationEvidence["continuous_auto_dimensioning_restored"] = false;
        plan.NativeOperationEvidence["overconstrained_modal_alert_dismissed"] = false;
        plan.NativeOperationEvidence["overconstrained_modal_alert_dismissed_count"] = 0;
        plan.NativeOperationEvidence["overconstrained_modal_alert_guard_join_timeout"] = false;
        plan.NativeOperationEvidence["ui_alert_preferences_available"] = prefGuard.HasUiAlertPrefs;
        plan.NativeOperationEvidence["display_alerts_on_warnings_before"] = prefGuard.HasUiAlertPrefs
            ? (object)prefGuard.OrigDisplayAlertsOnWarnings : null;
        plan.NativeOperationEvidence["display_alerts_on_information_before"] = prefGuard.HasUiAlertPrefs
            ? (object)prefGuard.OrigDisplayAlertsOnInformation : null;
        plan.NativeOperationEvidence["update_failure_report_before"] = prefGuard.OrigUpdateFailureReport;
        plan.NativeOperationEvidence["interrupt_update_on_warning_before"] = prefGuard.OrigInterruptOnWarning;
        plan.NativeOperationEvidence["interrupt_update_on_error_before"] = prefGuard.OrigInterruptOnError;
        plan.NativeOperationEvidence["ui_alerts_suppressed"] = false;
        plan.NativeOperationEvidence["ui_alerts_restored"] = false;
        try
        {
            if (prefGuard.OrigSessionAutoDim)
            {
                state.Session.Preferences.Sketch.ContinuousAutoDimensioning = false;
                prefGuard.SessionAutoDimChanged = true;
            }
            if (prefGuard.OrigSketchAutoDim)
            {
                plan.Sketch.Preferences.ContinuousAutoDimensioningSetting = false;
                prefGuard.SketchAutoDimChanged = true;
            }
            plan.NativeOperationEvidence["continuous_auto_dimensioning_suppressed"] = true;

            if (prefGuard.OrigUpdateFailureReport)
            {
                state.Session.Preferences.Modeling.UpdateFailureReportPreference = false;
                prefGuard.UpdateFailureReportChanged = true;
            }
            if (prefGuard.OrigInterruptOnWarning)
            {
                state.Session.Preferences.Modeling.InterruptUpdateOnWarning = false;
                prefGuard.InterruptOnWarningChanged = true;
            }
            if (prefGuard.OrigInterruptOnError)
            {
                state.Session.Preferences.Modeling.InterruptUpdateOnError = false;
                prefGuard.InterruptOnErrorChanged = true;
            }
            if (prefGuard.HasUiAlertPrefs)
            {
                NXOpen.Preferences.SessionUserInterfaceUI uiPrefs = TryGetUg11RefConvUiPrefs(state.Session);
                if (uiPrefs != null)
                {
                    if (prefGuard.OrigDisplayAlertsOnWarnings)
                    {
                        uiPrefs.DisplayAlertsOnWarnings = false;
                        prefGuard.DisplayAlertsOnWarningsChanged = true;
                    }
                    if (prefGuard.OrigDisplayAlertsOnInformation)
                    {
                        uiPrefs.DisplayAlertsOnInformation = false;
                        prefGuard.DisplayAlertsOnInformationChanged = true;
                    }
                }
            }
            plan.NativeOperationEvidence["ui_alerts_suppressed"] = true;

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
                    if (Ug11RefConvSolverStatusWorsenedOrInvalid(plan.SolverBefore, plan.SolverCalculatedAfter))
                    {
                        plan.NativeOperationEvidence["early_solver_status_reject"] = true;
                        throw new M2ModelException("REFERENCE_CONVERSION_VERIFY_FAILED",
                            "UG11 sketch solver reported overconstrained or invalid status after F11 conversion");
                    }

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

            if (prefGuard.SketchAutoDimChanged)
            {
                plan.Sketch.Preferences.ContinuousAutoDimensioningSetting = prefGuard.OrigSketchAutoDim;
                if (plan.Sketch.Preferences.ContinuousAutoDimensioningSetting == prefGuard.OrigSketchAutoDim)
                    prefGuard.SketchAutoDimChanged = false;
            }
            if (prefGuard.SessionAutoDimChanged)
            {
                state.Session.Preferences.Sketch.ContinuousAutoDimensioning = prefGuard.OrigSessionAutoDim;
                if (state.Session.Preferences.Sketch.ContinuousAutoDimensioning == prefGuard.OrigSessionAutoDim)
                    prefGuard.SessionAutoDimChanged = false;
            }
            bool sessionAutoDimReadback = state.Session.Preferences.Sketch.ContinuousAutoDimensioning;
            bool sketchAutoDimReadback = plan.Sketch.Preferences.ContinuousAutoDimensioningSetting;
            plan.NativeOperationEvidence["session_continuous_auto_dimensioning_after"] = sessionAutoDimReadback;
            plan.NativeOperationEvidence["sketch_continuous_auto_dimensioning_after"] = sketchAutoDimReadback;
            if (sessionAutoDimReadback != prefGuard.OrigSessionAutoDim ||
                sketchAutoDimReadback != prefGuard.OrigSketchAutoDim)
                throw new M2ModelException("SKETCH_PREFERENCE_RESTORE_FAILED",
                    "UG11 continuous auto-dimensioning preferences did not restore to their prior values");
            plan.NativeOperationEvidence["continuous_auto_dimensioning_restored"] = true;

            int updateErrors = state.Session.UpdateManager.DoUpdate(mark);
            plan.NativeOperationEvidence["update_error_count"] = updateErrors;

            if (prefGuard.UpdateFailureReportChanged)
            {
                state.Session.Preferences.Modeling.UpdateFailureReportPreference = prefGuard.OrigUpdateFailureReport;
                if (state.Session.Preferences.Modeling.UpdateFailureReportPreference == prefGuard.OrigUpdateFailureReport)
                    prefGuard.UpdateFailureReportChanged = false;
            }
            if (prefGuard.InterruptOnWarningChanged)
            {
                state.Session.Preferences.Modeling.InterruptUpdateOnWarning = prefGuard.OrigInterruptOnWarning;
                if (state.Session.Preferences.Modeling.InterruptUpdateOnWarning == prefGuard.OrigInterruptOnWarning)
                    prefGuard.InterruptOnWarningChanged = false;
            }
            if (prefGuard.InterruptOnErrorChanged)
            {
                state.Session.Preferences.Modeling.InterruptUpdateOnError = prefGuard.OrigInterruptOnError;
                if (state.Session.Preferences.Modeling.InterruptUpdateOnError == prefGuard.OrigInterruptOnError)
                    prefGuard.InterruptOnErrorChanged = false;
            }
            bool uiAlertsReadbackOk = true;
            if (prefGuard.HasUiAlertPrefs)
            {
                NXOpen.Preferences.SessionUserInterfaceUI uiPrefsAfter = TryGetUg11RefConvUiPrefs(state.Session);
                if (uiPrefsAfter == null)
                {
                    uiAlertsReadbackOk = false;
                }
                else
                {
                    if (prefGuard.DisplayAlertsOnWarningsChanged)
                    {
                        uiPrefsAfter.DisplayAlertsOnWarnings = prefGuard.OrigDisplayAlertsOnWarnings;
                        if (uiPrefsAfter.DisplayAlertsOnWarnings == prefGuard.OrigDisplayAlertsOnWarnings)
                            prefGuard.DisplayAlertsOnWarningsChanged = false;
                    }
                    if (prefGuard.DisplayAlertsOnInformationChanged)
                    {
                        uiPrefsAfter.DisplayAlertsOnInformation = prefGuard.OrigDisplayAlertsOnInformation;
                        if (uiPrefsAfter.DisplayAlertsOnInformation == prefGuard.OrigDisplayAlertsOnInformation)
                            prefGuard.DisplayAlertsOnInformationChanged = false;
                    }
                    bool warningsAfter = uiPrefsAfter.DisplayAlertsOnWarnings;
                    bool infoAfter = uiPrefsAfter.DisplayAlertsOnInformation;
                    plan.NativeOperationEvidence["display_alerts_on_warnings_after"] = warningsAfter;
                    plan.NativeOperationEvidence["display_alerts_on_information_after"] = infoAfter;
                    uiAlertsReadbackOk = warningsAfter == prefGuard.OrigDisplayAlertsOnWarnings &&
                        infoAfter == prefGuard.OrigDisplayAlertsOnInformation;
                }
            }
            bool updateFailureReportAfter = state.Session.Preferences.Modeling.UpdateFailureReportPreference;
            bool interruptWarningAfter = state.Session.Preferences.Modeling.InterruptUpdateOnWarning;
            bool interruptErrorAfter = state.Session.Preferences.Modeling.InterruptUpdateOnError;
            plan.NativeOperationEvidence["update_failure_report_after"] = updateFailureReportAfter;
            plan.NativeOperationEvidence["interrupt_update_on_warning_after"] = interruptWarningAfter;
            plan.NativeOperationEvidence["interrupt_update_on_error_after"] = interruptErrorAfter;
            bool modelingAlertsReadbackOk =
                updateFailureReportAfter == prefGuard.OrigUpdateFailureReport &&
                interruptWarningAfter == prefGuard.OrigInterruptOnWarning &&
                interruptErrorAfter == prefGuard.OrigInterruptOnError;
            if (!modelingAlertsReadbackOk || !uiAlertsReadbackOk)
                throw new M2ModelException("SKETCH_PREFERENCE_RESTORE_FAILED",
                    "UG11 UI alert or modeling update interrupt preferences did not restore to their prior values");
            plan.NativeOperationEvidence["ui_alerts_restored"] = true;

            if (updateErrors != 0)
                throw new M2ModelException("UPDATE_FAILED",
                    "UG11 update reported errors after F11 conversion");

            Dictionary<string, object> afterCapture = Capture(binding, state);
            Sketch afterSketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
            if (afterSketch == null || !String.Equals(afterSketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal))
                throw new M2ModelException("REFERENCE_CONVERSION_TARGET_LOST",
                    "target Sketch could not be resolved after F11 conversion");
            Ug11SketchReferenceConversionLiveState after = CaptureUg11RefConvLiveState(
                binding, state, afterSketch, afterCapture, uf, plan.Objects);
            Ug11RefConvCaptureAfter(plan, after);
            List<Ug11SketchReferenceConversionObjectState> objectsAfter = ResolveUg11SketchReferenceConversionObjects(
                state.Part, afterSketch, uf, plan.Request.ObjectIds, plan.TargetState, after.ReferenceStates);
            Ug11RefConvUpdateObjectComputedSizes(plan.Objects, objectsAfter);
            plan.SolverAfter = after.Solver;
            plan.NativeOperationEvidence["solver_after"] = plan.SolverAfter;

            plan.AppliedEvidence = EvaluateUg11SketchReferenceConversion(plan, after,
                objectsAfter, native.Evidence, true);
            plan.NativeOperationEvidence["postcondition_evidence"] = plan.AppliedEvidence;
            if (!Ug11RefConvChecksPassed(plan.AppliedEvidence))
                throw new M2ModelException("REFERENCE_CONVERSION_VERIFY_FAILED",
                    "UG11 changed an unrequested F11 state or a required postcondition did not hold");

            Dictionary<string, object> result = BuildUg11SketchReferenceConversionResult(plan,
                binding.RevisionId, "APPLIED", true, plan.AppliedEvidence, objectsAfter);
            plan.Execution = Ug11CornerExec("APPLIED", binding.RevisionId, result, null, null);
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
            if (prefGuard.HasPendingSessionRestore())
            {
                Exception failurePrefEx;
                RestoreUg11RefConvSessionPrefsBestEffort(state.Session, prefGuard,
                    plan.NativeOperationEvidence, "failure_pref_restore", out failurePrefEx);
            }
            plan.NativeOperationEvidence["native_exception_type"] = ex.GetType().FullName;
            plan.NativeOperationEvidence["native_exception_code"] = Ug11RefConvExceptionCode(ex);
            plan.NativeOperationEvidence["native_exception_message"] = Ug11RefConvSafeMessage(ex);
            M3ExecutionResult restored = RestoreUg11SketchReferenceConversionPlan(
                binding, state, plan, mark, ex, prefGuard);
            if (restored.State == "ROLLED_BACK" || restored.State == "UNCHANGED") retainMark = false;
            plan.Execution = restored;
            return restored;
        }
        finally
        {
            bool sessionPrefCleanupFailed = false;
            Exception sessionPrefCleanupEx = null;
            if (prefGuard.HasPendingSessionRestore())
            {
                bool allRestored = RestoreUg11RefConvSessionPrefsBestEffort(state.Session, prefGuard,
                    plan.NativeOperationEvidence, "finally_pref_restore", out sessionPrefCleanupEx);
                if (allRestored)
                    plan.NativeOperationEvidence["finally_session_prefs_restored"] = true;
                else
                    sessionPrefCleanupFailed = true;
            }
            if (sessionPrefCleanupFailed)
            {
                plan.Applied = false;
                if (prefGuard.SessionAutoDimChanged)
                    plan.NativeOperationEvidence["continuous_auto_dimensioning_restored"] = false;
                if (prefGuard.HasPendingAlertRestore())
                    plan.NativeOperationEvidence["ui_alerts_restored"] = false;
                if (sessionPrefCleanupEx != null)
                {
                    plan.NativeOperationEvidence["finally_pref_restore_exception_type"] =
                        sessionPrefCleanupEx.GetType().FullName;
                    plan.NativeOperationEvidence["finally_pref_restore_exception_message"] =
                        Ug11RefConvSafeMessage(sessionPrefCleanupEx);
                }
                if (plan.Execution != null)
                {
                    plan.Execution.State = "UNKNOWN";
                    plan.Execution.ErrorCode = "SKETCH_PREFERENCE_RESTORE_FAILED";
                    plan.Execution.ErrorMessage = sessionPrefCleanupEx == null
                        ? "UG11 session Sketch/UI alert preferences could not be restored to their prior values."
                        : "UG11 session Sketch/UI alert preference restore failed: " + sessionPrefCleanupEx.GetType().Name;
                    if (plan.Execution.Result == null)
                        plan.Execution.Result = new Dictionary<string, object>(StringComparer.Ordinal);
                    plan.Execution.Result["state"] = "UNKNOWN";
                    plan.Execution.Result["mutation_state"] = "UNKNOWN";
                    plan.Execution.Result["verified"] = false;
                    plan.Execution.Result["undo_mark_id"] = mark.ToString();
                    plan.Execution.Result["undo_mark_cleanup"] = "retained";
                }
                retainMark = true;
            }
            if (!retainMark)
            {
                try
                {
                    state.Session.DeleteUndoMark(mark, null);
                    plan.NativeOperationEvidence["undo_mark_closed"] = true;
                }
                catch (Exception cleanup)
                {
                    // The returned object is shared with the caller. Never report
                    // success or a clean rollback if mark cleanup is uncertain.
                    plan.Applied = false;
                    plan.NativeOperationEvidence["undo_mark_closed"] = false;
                    plan.NativeOperationEvidence["undo_mark_close_exception_type"] = cleanup.GetType().FullName;
                    plan.NativeOperationEvidence["undo_mark_close_exception_message"] = Ug11RefConvSafeMessage(cleanup);
                    if (plan.Execution == null) throw;
                    plan.Execution.State = "UNKNOWN";
                    plan.Execution.ErrorCode = "UNDO_CLEANUP_UNKNOWN";
                    plan.Execution.ErrorMessage = "Undo mark cleanup failed: " + cleanup.GetType().Name;
                    if (plan.Execution.Result == null)
                        plan.Execution.Result = new Dictionary<string, object>(StringComparer.Ordinal);
                    plan.Execution.Result["state"] = "UNKNOWN";
                    plan.Execution.Result["mutation_state"] = "UNKNOWN";
                    plan.Execution.Result["verified"] = false;
                    plan.Execution.Result["undo_mark_id"] = mark.ToString();
                    plan.Execution.Result["undo_mark_cleanup"] = "unknown";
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
            throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                "UF session is unavailable before F11 verification");
        bool dirtyBeforeVerify;
        try { dirtyBeforeVerify = uf.Part.IsModified(state.Part.Tag); }
        catch (Exception ex)
        {
            throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                "could not read modified state before F11 verification (" + ex.GetType().Name + ")");
        }

        Dictionary<string, object> measured = new Dictionary<string, object>(StringComparer.Ordinal);
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        bool verified = false;
        List<Ug11SketchReferenceConversionObjectState> verifiedObjectsAfter = null;
        try
        {
            Ug11WriteScope.Validate(state.Session, state.Part);
            Sketch sketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
            if (sketch == null || !String.Equals(sketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal) ||
                sketch.Feature == null || !String.Equals(sketch.Feature.Tag.ToString(), plan.FeatureTag, StringComparison.Ordinal))
                throw new M2ModelException("SKETCH_NOT_FOUND",
                    "F11 target Sketch is unavailable during verification");
            Dictionary<string, object> captured = Capture(binding, state);
            Ug11SketchReferenceConversionLiveState current = CaptureUg11RefConvLiveState(
                binding, state, sketch, captured, uf, plan.Objects);
            verifiedObjectsAfter = ResolveUg11SketchReferenceConversionObjects(
                state.Part, sketch, uf, plan.Request.ObjectIds, plan.TargetState, current.ReferenceStates);
            Ug11RefConvUpdateObjectComputedSizes(plan.Objects, verifiedObjectsAfter);
            Dictionary<string, object> factoryEvidence = plan.NativeOperationEvidence != null &&
                plan.NativeOperationEvidence.ContainsKey("factory")
                ? plan.NativeOperationEvidence["factory"] as Dictionary<string, object> : null;
            Dictionary<string, object> evidence = EvaluateUg11SketchReferenceConversion(
                plan, current, verifiedObjectsAfter, factoryEvidence, false);
            measured["execute_evidence"] = plan.AppliedEvidence;
            measured["live_evidence"] = evidence;
            Dictionary<string, object> liveChecks = evidence["checks"] as Dictionary<string, object>;
            if (liveChecks != null)
                foreach (KeyValuePair<string, object> item in liveChecks) checks[item.Key] = item.Value;
            verified = Ug11RefConvChecksPassed(evidence);
        }
        catch (Exception ex)
        {
            M2ModelException model = ex as M2ModelException;
            if (model != null && String.Equals(model.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
                throw;
            verified = false;
            measured["verification_exception_type"] = ex.GetType().FullName;
            measured["verification_exception_message"] = Ug11RefConvSafeMessage(ex);
            foreach (string name in Ug11RefConvCheckNames)
                if (!checks.ContainsKey(name)) checks[name] = Ug11CornerCheck("MISMATCH", null);
        }
        finally
        {
            bool dirtyAfterVerify;
            try { dirtyAfterVerify = uf.Part.IsModified(state.Part.Tag); }
            catch (Exception ex)
            {
                throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                    "could not read modified state after F11 verification (" + ex.GetType().Name + ")");
            }
            if (dirtyAfterVerify != dirtyBeforeVerify)
                throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                    "F11 verification unexpectedly modified part dirty state");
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
            ErrorMessage = verified ? null : "Live UG11 F11 target states or preserved Sketch state did not match the applied conversion."
        };
    }

    private M3ExecutionResult RestoreUg11SketchReferenceConversionPlan(M2ModelBinding binding,
        State state, Ug11SketchReferenceConversionPlan plan, Session.UndoMarkId mark,
        Exception operationException, Ug11RefConvPreferenceGuard prefGuard)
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
        restore["work_region_scope_before_conversion"] = "UG11_API_UNAVAILABLE";
        restore["work_region_scope_after_conversion"] = "UG11_API_UNAVAILABLE";
        restore["calculate_status_called"] = false;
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
                int errors = state.Session.UpdateManager.DoUpdate(mark);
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

        bool restored = false;
        string restoredRevision = binding == null ? null : binding.RevisionId;
        List<Ug11SketchReferenceConversionObjectState> restoredObjects = null;
        bool? dirtyAfterUndo = null;
        Dictionary<string, object> solverAfterUndo = null;
        List<object> candidatesAfterUndo = null;
        if (undoSucceeded && updateSucceeded)
        {
            try
            {
                UFSession uf = UFSession.GetUFSession();
                if (uf == null) throw new M2ModelException("MODEL_READ_FAILED", "UF session unavailable during rollback readback");
                Sketch sketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
                Dictionary<string, object> capture = Capture(binding, state);
                restoredRevision = binding.RevisionId;
                Ug11SketchReferenceConversionLiveState live = CaptureUg11RefConvLiveState(
                    binding, state, sketch, capture, uf, plan.Objects);
                dirtyAfterUndo = live.Dirty;
                solverAfterUndo = live.Solver;
                candidatesAfterUndo = live.ContourCandidates;
                List<Ug11SketchReferenceConversionObjectState> objects = ResolveUg11SketchReferenceConversionObjects(
                    state.Part, sketch, uf, plan.Request.ObjectIds, plan.TargetState, live.ReferenceStates);
                restoredObjects = objects;
                bool tagsRestored = Ug11P2ReadSupport.SameTagSets(plan.ObjectTagsBefore,
                    Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf));

                bool active = String.Equals(plan.ActiveSketchTagBefore, live.ActiveSketchTag, StringComparison.Ordinal);
                bool semantic = Ug11RefConvValuesEqual(plan.SemanticBeforeTree, live.SemanticTree,
                    Ug11RefConvGeomAbsTolMm, Ug11RefConvGeomRelTol) &&
                    Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, live.Volumes);
                bool fullGeometry = Ug11RefConvValuesEqual(plan.FullGeometryBefore, live.FullGeometry,
                    Ug11RefConvGeomAbsTolMm, Ug11RefConvGeomRelTol);
                bool geometry = Ug11RefConvPureGeometryMapsEqual(plan.GeometryBefore, live.Geometry);
                bool constraints = Ug11RefConvConstraintMapsEqual(plan.ConstraintsBefore, live.Constraints, null, null);
                bool dimensionAssociations = String.Equals(plan.DimensionAssociationsBefore,
                    live.DimensionAssociations, StringComparison.Ordinal);
                bool frames = Ug11OffsetStringMapsEqual(plan.FramesBefore, live.Frames);
                bool references = Ug11OffsetIntMapsEqual(plan.ReferenceStatesBefore, live.ReferenceStates);
                bool sourceAssociations = Ug11RefConvValuesEqual(plan.SourceAssociationsTreeBefore,
                    live.SourceAssociationsTree, Ug11RefConvGeomAbsTolMm, Ug11RefConvGeomRelTol);
                bool history = String.Equals(plan.HistoryBefore, live.History, StringComparison.Ordinal);
                bool features = String.Equals(plan.FeatureInventoryBefore, live.FeatureInventory, StringComparison.Ordinal) &&
                    Ug11RefConvStringListsEqual(plan.FeatureOrderTagsBefore, live.FeatureOrderTags);
                bool expressions = String.Equals(plan.ExpressionsBefore, live.Expressions, StringComparison.Ordinal);
                bool bodies = Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, live.Volumes) &&
                    StringDictionariesEqual(plan.BodySignaturesBefore, live.BodySignatures);
                bool curves = Ug11RefConvCurveInventoriesEqual(plan.CurveInventoryBefore, live.CurveInventory);
                bool helpers = PatternHelperTagInventoriesEqual(plan.HelperTagsBefore, live.HelperTags);
                bool dirty = plan.DirtyBefore == live.Dirty;
                bool solver = Ug11RefConvSolverSnapshotsEqual(plan.SolverBeforePrepare, live.Solver);
                bool objectsRestored = Ug11RefConvObjectsAtPrepareState(plan.Objects, objects);
                bool sessionPrefRestored = prefGuard != null && state.Session.Preferences != null &&
                    state.Session.Preferences.Sketch != null &&
                    state.Session.Preferences.Sketch.ContinuousAutoDimensioning == prefGuard.OrigSessionAutoDim;
                bool sketchPrefRestored = prefGuard != null && sketch != null &&
                    sketch.Preferences != null &&
                    sketch.Preferences.ContinuousAutoDimensioningSetting == prefGuard.OrigSketchAutoDim;
                bool autoDimPrefsRestored = sessionPrefRestored && sketchPrefRestored;
                bool modelingAlertPrefsRestored = prefGuard != null && state.Session.Preferences != null &&
                    state.Session.Preferences.Modeling != null &&
                    state.Session.Preferences.Modeling.UpdateFailureReportPreference == prefGuard.OrigUpdateFailureReport &&
                    state.Session.Preferences.Modeling.InterruptUpdateOnWarning == prefGuard.OrigInterruptOnWarning &&
                    state.Session.Preferences.Modeling.InterruptUpdateOnError == prefGuard.OrigInterruptOnError;
                bool uiDisplayAlertPrefsRestored = true;
                if (prefGuard != null && prefGuard.HasUiAlertPrefs)
                {
                    NXOpen.Preferences.SessionUserInterfaceUI uiPrefsRestored = TryGetUg11RefConvUiPrefs(state.Session);
                    uiDisplayAlertPrefsRestored = uiPrefsRestored != null &&
                        uiPrefsRestored.DisplayAlertsOnWarnings == prefGuard.OrigDisplayAlertsOnWarnings &&
                        uiPrefsRestored.DisplayAlertsOnInformation == prefGuard.OrigDisplayAlertsOnInformation;
                }
                bool uiAlertPrefsRestored = modelingAlertPrefsRestored && uiDisplayAlertPrefsRestored;
                plan.NativeOperationEvidence["continuous_auto_dimensioning_restored"] = autoDimPrefsRestored;
                plan.NativeOperationEvidence["ui_alerts_restored"] = uiAlertPrefsRestored;

                restore["active_sketch_tag_after"] = live.ActiveSketchTag;
                restore["active_sketch_restored"] = active;
                restore["semantic_state_restored"] = semantic;
                restore["full_geometry_restored"] = fullGeometry;
                restore["sketch_geometry_restored"] = geometry;
                restore["constraints_restored"] = constraints;
                restore["dimension_associations_restored"] = dimensionAssociations;
                restore["frames_restored"] = frames;
                restore["reference_status_restored"] = references;
                restore["source_associations_restored"] = sourceAssociations;
                restore["history_restored"] = history;
                restore["feature_inventory_restored"] = features;
                restore["expressions_restored"] = expressions;
                restore["bodies_restored"] = bodies;
                restore["global_curve_inventory_restored"] = curves;
                restore["helper_inventory_restored"] = helpers;
                restore["dirty_state_restored"] = dirty;
                restore["solver_status_restored"] = solver;
                restore["selected_object_states_restored"] = objectsRestored;
                restore["object_tags_restored"] = tagsRestored;
                restore["session_continuous_auto_dimensioning_restored"] = sessionPrefRestored;
                restore["sketch_continuous_auto_dimensioning_restored"] = sketchPrefRestored;
                restore["auto_dimensioning_preferences_restored"] = autoDimPrefsRestored;
                restore["modeling_alert_preferences_restored"] = modelingAlertPrefsRestored;
                restore["ui_display_alert_preferences_restored"] = uiDisplayAlertPrefsRestored;
                restore["ui_alert_preferences_restored"] = uiAlertPrefsRestored;
                restored = active && semantic && fullGeometry && geometry && constraints &&
                    dimensionAssociations && frames && references && sourceAssociations && history &&
                    features && expressions && bodies && curves && helpers && dirty && solver &&
                    objectsRestored && tagsRestored && autoDimPrefsRestored && uiAlertPrefsRestored;
            }
            catch (Exception readbackException)
            {
                restore["restoration_readback_exception_type"] = readbackException.GetType().FullName;
                restore["restoration_readback_exception_message"] = Ug11RefConvSafeMessage(readbackException);
            }
        }

        restore["revision_id"] = restoredRevision;
        restore["full_restoration_proven"] = restored;
        plan.NativeOperationEvidence["rollback"] = restore;

        string resultState = restored ? (nativeCalled ? "ROLLED_BACK" : "UNCHANGED") : "UNKNOWN";
        Dictionary<string, object> result = BuildUg11SketchReferenceConversionResult(plan,
            restoredRevision, resultState, false, restore, restoredObjects,
            true, dirtyAfterUndo, solverAfterUndo, candidatesAfterUndo);
        if (!restored)
        {
            result["undo_mark_id"] = mark.ToString();
            result["undo_mark_cleanup"] = "retained";
            return Ug11CornerExec("UNKNOWN", restoredRevision, result,
                "ROLLBACK_UNVERIFIED", "UG11 Undo could not prove full restoration of the F11 baseline.");
        }
        return Ug11CornerExec(resultState, restoredRevision, result,
            Ug11RefConvExceptionCode(operationException),
            "UG11 F11 failed and Undo proved restoration of the captured Sketch and Part state.");
    }

    private static Ug11SketchReferenceConversionLiveState CaptureUg11RefConvLiveState(
        M2ModelBinding binding, State state, Sketch sketch, Dictionary<string, object> capture,
        UFSession uf, List<Ug11SketchReferenceConversionObjectState> objects)
    {
        if (state == null || state.Part == null || sketch == null || capture == null || uf == null)
            throw new M2ModelException("MODEL_READ_FAILED",
                "F11 state capture requires a Work Part, Sketch, UF session and semantic snapshot");
        Part part = state.Part;
        string sketchId = Ug11P2ReadSupport.RequiredJournalId(sketch, "F11 Sketch");
        if (sketch.Feature == null)
            throw new M2ModelException("UNSUPPORTED_SKETCH_HISTORY",
                "F11 target Sketch has no native Sketch feature");
        string targetFeatureId = Ug11P2ReadSupport.RequiredJournalId(sketch.Feature, "F11 target Sketch feature");
        string targetFeatureTag = sketch.Feature.Tag.ToString();

        List<string> featureOrderTags;
        Dictionary<string, Ug11RefConvFeatureState> featureStates =
            CaptureUg11RefConvFeatureStates(part, out featureOrderTags);
        string featureInventory = Ug11RefConvFeatureInventoryText(featureStates);
        string history = Ug11RefConvHistoryText(featureStates, featureOrderTags);
        string featureInventoryNormalized = Ug11RefConvFeatureInventoryProjectionText(
            featureStates, targetFeatureTag, objects);
        string historyNormalized = Ug11RefConvHistoryProjectionText(
            featureStates, featureOrderTags, targetFeatureTag, objects);

        Dictionary<string, int> references = CaptureAllUg11OffsetReferenceStates(part, uf);
        List<object> contourCandidates;
        string contourCandidatesText;
        CaptureUg11RefConvContourCandidates(sketch, uf, references,
            out contourCandidates, out contourCandidatesText);
        Sketch active = state.Session.ActiveSketch;
        Dictionary<string, object> solver = CaptureUg11RefConvSolver(sketch);

        Dictionary<string, Dictionary<string, object>> curveInventory = CaptureUg11RefConvCurveInventory(part);
        Dictionary<string, double?> volumes;
        Dictionary<string, object> semanticTree = Ug11RefConvScrubbedSemanticTree(capture, out volumes);
        Dictionary<string, object> semanticNormalizedTree = Ug11RefConvSemanticProjectionTree(
            capture, sketchId, targetFeatureId, objects);
        List<object> fullGeometry = CaptureUg11RefConvFullGeometry(part);
        Dictionary<string, Dictionary<string, object>> geometry = CaptureUg11RefConvSketchGeometry(part);
        Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> constraints =
            CaptureAllUg11OffsetConstraints(part);
        Dictionary<string, string> frames = CaptureAllUg11OffsetFrames(part);
        string dimensionAssociations = CaptureUg11RefConvDimensionAssociations(part, objects);
        List<object> sourceAssociationsTree = CaptureUg11RefConvSourceAssociations(part, uf, featureStates);
        string sourceAssociations = M2Json.CanonicalText(sourceAssociationsTree);
        Dictionary<string, string> bodySignatures = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(part);
        string expressions = M2Json.CanonicalText(capture["expressions"]);
        string expressionsNormalized = Ug11RefConvExpressionProjection(capture, objects);
        Dictionary<string, List<string>> helperTags = CaptureUg11PatternPartHelperTags(part);

        bool dirty;
        try { dirty = uf.Part.IsModified(part.Tag); }
        catch (Exception ex)
        {
            throw new M2ModelException("MODEL_READ_FAILED",
                "could not read F11 Work Part dirty state after snapshot getters (" + ex.GetType().Name + ")");
        }

        return new Ug11SketchReferenceConversionLiveState
        {
            Capture = capture,
            SemanticTree = semanticTree,
            SemanticNormalizedTree = semanticNormalizedTree,
            Volumes = volumes,
            FullGeometry = fullGeometry,
            Geometry = geometry,
            Constraints = constraints,
            Frames = frames,
            ReferenceStates = references,
            DimensionAssociations = dimensionAssociations,
            SourceAssociations = sourceAssociations,
            SourceAssociationsTree = sourceAssociationsTree,
            BodySignatures = bodySignatures,
            FeatureOrderTags = featureOrderTags,
            FeatureStates = featureStates,
            FeatureInventory = featureInventory,
            FeatureInventoryNormalized = featureInventoryNormalized,
            History = history,
            HistoryNormalized = historyNormalized,
            Expressions = expressions,
            ExpressionsNormalized = expressionsNormalized,
            CurveInventory = curveInventory,
            HelperTags = helperTags,
            Dirty = dirty,
            ActiveSketchTag = active == null ? null : active.Tag.ToString(),
            Solver = solver,
            ContourCandidates = contourCandidates,
            ContourCandidatesText = contourCandidatesText
        };
    }

    // Trap A: pure geometry-only snapshot WITHOUT reference_status so curve active<->reference
    // conversions do not falsely fail sketch_geometry preservation.
    private static Dictionary<string, Dictionary<string, object>> CaptureUg11RefConvSketchGeometry(Part part)
    {
        if (part == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Work Part is unavailable during F11 geometry capture");
        Dictionary<string, Dictionary<string, object>> map =
            new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        Sketch[] sketches = part.Sketches.ToArray();
        if (sketches == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Part.Sketches returned null during F11 geometry capture");
        foreach (Sketch sk in sketches)
        {
            if (sk == null)
                throw new M2ModelException("UNSUPPORTED_MODEL", "Sketch inventory contains null during F11 geometry capture");
            string skTag = sk.Tag.ToString();
            NXObject[] geom = sk.GetAllGeometry();
            if (geom == null)
                throw new M2ModelException("MODEL_READ_FAILED", "Sketch.GetAllGeometry returned null during F11 geometry capture");
            foreach (NXObject item in geom)
            {
                if (item == null)
                    throw new M2ModelException("UNSUPPORTED_MODEL", "Sketch geometry contains null during F11 geometry capture");
                string tag = item.Tag.ToString();
                if (String.IsNullOrEmpty(tag) || map.ContainsKey(tag))
                    throw new M2ModelException("MODEL_READ_FAILED", "missing or duplicate geometry Tag during F11 capture");
                string typeName = item.GetType().Name;
                Dictionary<string, object> def = Ug11RefConvPureGeometryDefinition(item);
                def["tag"] = tag;
                def["sketch_tag"] = skTag;
                def["object_type"] = typeName;
                map.Add(tag, def);
            }
        }
        return map;
    }

    private static List<object> CaptureUg11RefConvFullGeometry(Part part)
    {
        if (part == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Work Part is unavailable during F11 full geometry capture");
        Sketch[] sketches = part.Sketches.ToArray();
        if (sketches == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Part.Sketches returned null during F11 full geometry capture");
        List<Dictionary<string, object>> sketchRecords = new List<Dictionary<string, object>>();
        foreach (Sketch sk in sketches)
        {
            if (sk == null)
                throw new M2ModelException("UNSUPPORTED_MODEL", "Sketch inventory contains null during F11 full geometry capture");
            string skTag = sk.Tag.ToString();
            string skId = Ug11P2ReadSupport.RequiredJournalId(sk, "F11 Sketch");
            Dictionary<string, NXObject> allObjects = new Dictionary<string, NXObject>(StringComparer.Ordinal);
            NXObject[] geom = sk.GetAllGeometry();
            if (geom == null)
                throw new M2ModelException("MODEL_READ_FAILED", "Sketch.GetAllGeometry returned null during F11 full geometry capture");
            foreach (NXObject item in geom)
            {
                if (item == null)
                    throw new M2ModelException("UNSUPPORTED_MODEL", "Sketch geometry contains null during F11 full geometry capture");
                string tag = item.Tag.ToString();
                if (!allObjects.ContainsKey(tag)) allObjects.Add(tag, item);
            }
            foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
            {
                if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
                SketchConstraint[] constraints = sk.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type);
                if (constraints == null)
                    throw new M2ModelException("MODEL_READ_FAILED", "Sketch constraints returned null during F11 full geometry capture");
                foreach (SketchConstraint constraint in constraints)
                {
                    if (constraint == null) continue;
                    SketchDimensionalConstraint dim = constraint as SketchDimensionalConstraint;
                    if (dim != null)
                    {
                        Sketch.DimensionGeometry[] operands = dim.GetDimensionGeometry();
                        if (operands == null)
                            throw new M2ModelException("MODEL_READ_FAILED", "dimension operands returned null during F11 full geometry capture");
                        foreach (Sketch.DimensionGeometry op in operands)
                        {
                            if (op.Geometry == null) continue;
                            string opTag = op.Geometry.Tag.ToString();
                            if (!allObjects.ContainsKey(opTag)) allObjects.Add(opTag, op.Geometry);
                        }
                    }
                    else
                    {
                        SketchGeometricConstraint geo = constraint as SketchGeometricConstraint;
                        if (geo != null)
                        {
                            Sketch.ConstraintGeometry[] operands = geo.GetGeometry();
                            if (operands == null)
                                throw new M2ModelException("MODEL_READ_FAILED", "geometric operands returned null during F11 full geometry capture");
                            foreach (Sketch.ConstraintGeometry op in operands)
                            {
                                if (op.Geometry == null) continue;
                                string opTag = op.Geometry.Tag.ToString();
                                if (!allObjects.ContainsKey(opTag)) allObjects.Add(opTag, op.Geometry);
                            }
                        }
                    }
                }
            }

            List<Dictionary<string, object>> geomRecords = new List<Dictionary<string, object>>();
            foreach (KeyValuePair<string, NXObject> pair in allObjects)
            {
                NXObject obj = pair.Value;
                Dictionary<string, object> def = Ug11RefConvPureGeometryDefinition(obj);
                def["tag"] = pair.Key;
                def["journal_id"] = Ug11P2ReadSupport.RequiredJournalId(obj, "F11 full geometry object");
                def["object_type"] = obj.GetType().Name;
                geomRecords.Add(def);
            }
            geomRecords.Sort(delegate(Dictionary<string, object> left, Dictionary<string, object> right)
            {
                return String.CompareOrdinal(Convert.ToString(left["tag"], CultureInfo.InvariantCulture),
                    Convert.ToString(right["tag"], CultureInfo.InvariantCulture));
            });
            List<object> geomObjects = new List<object>(geomRecords.Count);
            for (int i = 0; i < geomRecords.Count; i++) geomObjects.Add(geomRecords[i]);

            sketchRecords.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "sketch_tag", skTag },
                { "sketch_journal_id", skId },
                { "frame", Ug11P2ReadSupport.SketchFrameRecord(sk) },
                { "geometry", geomObjects }
            });
        }
        sketchRecords.Sort(delegate(Dictionary<string, object> left, Dictionary<string, object> right)
        {
            return String.CompareOrdinal(Convert.ToString(left["sketch_tag"], CultureInfo.InvariantCulture),
                Convert.ToString(right["sketch_tag"], CultureInfo.InvariantCulture));
        });
        List<object> output = new List<object>(sketchRecords.Count);
        for (int i = 0; i < sketchRecords.Count; i++) output.Add(sketchRecords[i]);
        return output;
    }

    private static Dictionary<string, object> Ug11RefConvPureGeometryDefinition(NXObject item)
    {
        Dictionary<string, object> def = new Dictionary<string, object>(StringComparer.Ordinal);
        Line line = item as Line;
        if (line != null)
        {
            def["start"] = Ug11P2ReadSupport.PointList(line.StartPoint);
            def["end"] = Ug11P2ReadSupport.PointList(line.EndPoint);
            return def;
        }
        Arc arc = item as Arc;
        if (arc != null)
        {
            Point3d c; Vector3d x, y;
            arc.GetOrientation(out c, out x, out y);
            def["center"] = Ug11P2ReadSupport.PointList(arc.CenterPoint);
            def["radius"] = Ug11P2ReadSupport.CleanZero(arc.Radius);
            def["start_angle"] = Ug11P2ReadSupport.CleanZero(arc.StartAngle);
            def["end_angle"] = Ug11P2ReadSupport.CleanZero(arc.EndAngle);
            def["orientation_x"] = Ug11P2ReadSupport.VectorList(x.X, x.Y, x.Z);
            def["orientation_y"] = Ug11P2ReadSupport.VectorList(y.X, y.Y, y.Z);
            return def;
        }
        Ellipse ellipse = item as Ellipse;
        if (ellipse != null)
        {
            double major, minor, sa, ea, rot; Point3d c;
            ellipse.GetParameters(out major, out minor, out sa, out ea, out rot, out c);
            Point3d fc; Vector3d x, y;
            ellipse.GetOrientation(out fc, out x, out y);
            def["center"] = Ug11P2ReadSupport.PointList(c);
            def["major"] = Ug11P2ReadSupport.CleanZero(major);
            def["minor"] = Ug11P2ReadSupport.CleanZero(minor);
            def["start_angle"] = Ug11P2ReadSupport.CleanZero(sa);
            def["end_angle"] = Ug11P2ReadSupport.CleanZero(ea);
            def["rotation"] = Ug11P2ReadSupport.CleanZero(rot);
            def["orientation_x"] = Ug11P2ReadSupport.VectorList(x.X, x.Y, x.Z);
            def["orientation_y"] = Ug11P2ReadSupport.VectorList(y.X, y.Y, y.Z);
            return def;
        }
        Spline spline = item as Spline;
        if (spline != null)
        {
            def["nurbs"] = Ug11P2ReadSupport.SplineDefinitionRecord(spline);
            return def;
        }
        NXOpen.Point pt = item as NXOpen.Point;
        if (pt != null)
        {
            def["coordinates"] = Ug11P2ReadSupport.PointList(pt.Coordinates);
            return def;
        }
        Curve genericCurve = item as Curve;
        if (genericCurve != null)
        {
            // sketch=null guarantees BuildSketchGeometry never embeds reference_status.
            List<object> records = Ug11P2ReadSupport.BuildSketchGeometry(null, new NXObject[] { genericCurve }, "mm");
            if (records == null || records.Count != 1)
                throw new M2ModelException("MODEL_READ_FAILED", "generic curve geometry readback returned no unique record");
            Dictionary<string, object> rec = records[0] as Dictionary<string, object>;
            if (rec == null)
                throw new M2ModelException("MODEL_READ_FAILED", "generic curve geometry readback returned an invalid record");
            rec.Remove("journal_id");
            rec.Remove("reference_status");
            rec.Remove("reference_status_value");
            rec.Remove("reference_curve_solver_semantics");
            def["curve_record"] = rec;
            return def;
        }
        return def;
    }

    private static Dictionary<string, Dictionary<string, object>> CaptureUg11RefConvCurveInventory(Part part)
    {
        if (part == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Work Part is unavailable during F11 curve inventory capture");
        Curve[] curves = part.Curves.ToArray();
        if (curves == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Part.Curves returned null during F11 curve inventory capture");
        Dictionary<string, Dictionary<string, object>> result =
            new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (Curve curve in curves)
        {
            if (curve == null)
                throw new M2ModelException("UNSUPPORTED_MODEL", "Part.Curves contains null during F11 capture");
            string tag = curve.Tag.ToString();
            if (String.IsNullOrEmpty(tag) || result.ContainsKey(tag))
                throw new M2ModelException("MODEL_READ_FAILED", "Part.Curves contains missing or duplicate Tag during F11 capture");
            // Passing sketch=null omits reference_status completely.
            List<object> records = Ug11P2ReadSupport.BuildSketchGeometry(null, new NXObject[] { curve }, "mm");
            if (records == null || records.Count != 1)
                throw new M2ModelException("MODEL_READ_FAILED", "Part.Curves geometry readback returned no unique record");
            Dictionary<string, object> record = records[0] as Dictionary<string, object>;
            if (record == null)
                throw new M2ModelException("MODEL_READ_FAILED", "Part.Curves geometry readback returned an invalid record");
            object detailStatus;
            if (!record.TryGetValue("detail_status", out detailStatus) ||
                !String.Equals(Convert.ToString(detailStatus, CultureInfo.InvariantCulture), "SUPPORTED", StringComparison.Ordinal))
                throw new M2ModelException("UNSUPPORTED_PART_GEOMETRY",
                    "F11 requires complete native geometry readback for every Part.Curves object; unsupported type " + curve.GetType().Name);
            record.Remove("journal_id");
            record["tag"] = tag;
            record["length_mm"] = Ug11P2ReadSupport.CleanZero(curve.GetLength());
            result.Add(tag, record);
        }
        return result;
    }

    private static Dictionary<string, Ug11RefConvFeatureState> CaptureUg11RefConvFeatureStates(Part part,
        out List<string> featureOrderTags)
    {
        if (part == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Work Part is unavailable during F11 feature capture");
        Feature[] features = part.Features.GetFeatures();
        if (features == null)
            throw new M2ModelException("MODEL_READ_FAILED", "feature inventory returned null during F11 capture");
        featureOrderTags = new List<string>(features.Length);
        Dictionary<string, Ug11RefConvFeatureState> result =
            new Dictionary<string, Ug11RefConvFeatureState>(StringComparer.Ordinal);
        foreach (Feature feature in features)
        {
            if (feature == null)
                throw new M2ModelException("UNSUPPORTED_MODEL", "feature inventory contains null during F11 capture");
            string tag = feature.Tag.ToString();
            if (String.IsNullOrEmpty(tag) || result.ContainsKey(tag))
                throw new M2ModelException("MODEL_READ_FAILED", "feature inventory contains missing or duplicate Tag during F11 capture");
            featureOrderTags.Add(tag);
            Feature[] parents = feature.GetParents();
            Feature[] children = feature.GetChildren();
            BodyFeature bf = feature as BodyFeature;
            Body[] bodies = bf == null ? new Body[0] : bf.GetBodies();
            Expression[] expressions = feature.GetExpressions();
            if (parents == null || children == null || bodies == null || expressions == null)
                throw new M2ModelException("MODEL_READ_FAILED", "feature relationship readback returned null during F11 capture");

            List<string> parentTags = new List<string>(parents.Length);
            foreach (Feature p in parents)
            {
                if (p == null) throw new M2ModelException("UNSUPPORTED_MODEL", "feature parents contain null");
                parentTags.Add(p.Tag.ToString());
            }
            List<string> childTags = new List<string>(children.Length);
            foreach (Feature c in children)
            {
                if (c == null) throw new M2ModelException("UNSUPPORTED_MODEL", "feature children contain null");
                childTags.Add(c.Tag.ToString());
            }
            List<string> bodyTags = new List<string>(bodies.Length);
            foreach (Body b in bodies)
            {
                if (b == null) throw new M2ModelException("UNSUPPORTED_MODEL", "feature bodies contain null");
                bodyTags.Add(b.Tag.ToString());
            }
            List<string> expressionNames = new List<string>(expressions.Length);
            foreach (Expression expr in expressions)
            {
                if (expr == null || String.IsNullOrEmpty(expr.Name))
                    throw new M2ModelException("UNSUPPORTED_MODEL", "feature expressions contain null or unnamed entry");
                expressionNames.Add(expr.Name);
            }
            parentTags.Sort(StringComparer.Ordinal);
            childTags.Sort(StringComparer.Ordinal);
            bodyTags.Sort(StringComparer.Ordinal);
            expressionNames.Sort(StringComparer.Ordinal);

            Ug11RefConvFeatureState item = new Ug11RefConvFeatureState
            {
                Feature = feature,
                Tag = tag,
                Id = Ug11P2ReadSupport.RequiredJournalId(feature, "F11 feature"),
                Type = feature.FeatureType ?? String.Empty,
                Suppressed = feature.Suppressed,
                ParentTags = parentTags,
                ChildTags = childTags,
                BodyTags = bodyTags,
                ExpressionNames = expressionNames
            };
            item.Signature = M2Json.CanonicalText(Ug11RefConvStableFeatureRecord(item));
            result.Add(tag, item);
        }
        return result;
    }

    private static Dictionary<string, object> Ug11RefConvStableFeatureRecord(Ug11RefConvFeatureState feature)
    {
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "tag", feature.Tag },
            { "journal_id", feature.Id },
            { "type", feature.Type },
            { "suppressed", feature.Suppressed },
            { "parent_tags", Ug11P2ReadSupport.ObjectStrings(feature.ParentTags) },
            { "child_tags", Ug11P2ReadSupport.ObjectStrings(feature.ChildTags) },
            { "body_tags", Ug11P2ReadSupport.ObjectStrings(feature.BodyTags) },
            { "expression_names", Ug11P2ReadSupport.ObjectStrings(feature.ExpressionNames) }
        };
    }

    private static string Ug11RefConvFeatureInventoryText(Dictionary<string, Ug11RefConvFeatureState> features)
    {
        List<Ug11RefConvFeatureState> ordered = new List<Ug11RefConvFeatureState>(features.Values);
        ordered.Sort(delegate(Ug11RefConvFeatureState left, Ug11RefConvFeatureState right)
        {
            return String.CompareOrdinal(left.Tag, right.Tag);
        });
        List<object> records = new List<object>(ordered.Count);
        foreach (Ug11RefConvFeatureState f in ordered) records.Add(Ug11RefConvStableFeatureRecord(f));
        return M2Json.CanonicalText(records);
    }

    private static string Ug11RefConvFeatureInventoryProjectionText(
        Dictionary<string, Ug11RefConvFeatureState> features, string targetFeatureTag,
        List<Ug11SketchReferenceConversionObjectState> objects)
    {
        if (features == null || String.IsNullOrEmpty(targetFeatureTag))
            throw new M2ModelException("MODEL_READ_FAILED", "F11 feature inventory projection requires the target Sketch feature");
        List<Ug11RefConvFeatureState> ordered = new List<Ug11RefConvFeatureState>(features.Values);
        ordered.Sort(delegate(Ug11RefConvFeatureState left, Ug11RefConvFeatureState right)
        {
            return String.CompareOrdinal(left.Tag, right.Tag);
        });
        List<object> records = new List<object>(ordered.Count);
        int targetMatches = 0;
        HashSet<string> changedNames = Ug11RefConvChangedExpressionNames(objects);
        foreach (Ug11RefConvFeatureState feature in ordered)
        {
            Dictionary<string, object> record = Ug11RefConvStableFeatureRecord(feature);
            if (String.Equals(feature.Tag, targetFeatureTag, StringComparison.Ordinal))
            {
                targetMatches++;
                Ug11RefConvRemoveSelectedExpressionNames(record, "expression_names", changedNames);
            }
            records.Add(record);
        }
        if (targetMatches != 1)
            throw new M2ModelException("MODEL_READ_FAILED", "F11 feature inventory must contain one target Sketch feature");
        return M2Json.CanonicalText(records);
    }

    private static string Ug11RefConvHistoryText(Dictionary<string, Ug11RefConvFeatureState> features,
        List<string> featureOrderTags)
    {
        List<Ug11RefConvFeatureState> ordered = new List<Ug11RefConvFeatureState>(features.Values);
        ordered.Sort(delegate(Ug11RefConvFeatureState left, Ug11RefConvFeatureState right)
        {
            return String.CompareOrdinal(left.Tag, right.Tag);
        });
        List<object> records = new List<object>(ordered.Count);
        foreach (Ug11RefConvFeatureState f in ordered) records.Add(Ug11RefConvStableFeatureRecord(f));
        List<object> projection = new List<object>
        {
            records,
            Ug11P2ReadSupport.ObjectStrings(featureOrderTags)
        };
        return M2Json.CanonicalText(projection);
    }

    private static string Ug11RefConvHistoryProjectionText(Dictionary<string, Ug11RefConvFeatureState> features,
        List<string> featureOrderTags, string targetFeatureTag,
        List<Ug11SketchReferenceConversionObjectState> objects)
    {
        if (features == null || featureOrderTags == null || String.IsNullOrEmpty(targetFeatureTag))
            throw new M2ModelException("MODEL_READ_FAILED", "F11 stable history projection requires a target Sketch feature");
        List<Ug11RefConvFeatureState> ordered = new List<Ug11RefConvFeatureState>(features.Values);
        ordered.Sort(delegate(Ug11RefConvFeatureState left, Ug11RefConvFeatureState right)
        {
            return String.CompareOrdinal(left.Tag, right.Tag);
        });
        List<object> records = new List<object>(ordered.Count);
        int targetMatches = 0;
        HashSet<string> changedNames = Ug11RefConvChangedExpressionNames(objects);
        foreach (Ug11RefConvFeatureState feature in ordered)
        {
            Dictionary<string, object> record = Ug11RefConvStableFeatureRecord(feature);
            if (String.Equals(feature.Tag, targetFeatureTag, StringComparison.Ordinal))
            {
                targetMatches++;
                Ug11RefConvRemoveSelectedExpressionNames(record, "expression_names", changedNames);
            }
            records.Add(record);
        }
        if (targetMatches != 1)
            throw new M2ModelException("MODEL_READ_FAILED", "F11 stable history must contain one target Sketch feature record");
        List<object> projection = new List<object>
        {
            records,
            Ug11P2ReadSupport.ObjectStrings(featureOrderTags)
        };
        return M2Json.CanonicalText(projection);
    }

    private static void Ug11RefConvRemoveSelectedExpressionNames(
        Dictionary<string, object> featureRecord, string expressionListName, HashSet<string> selectedNames)
    {
        if (featureRecord == null || selectedNames == null || selectedNames.Count == 0) return;
        object value;
        List<object> expressionNames = featureRecord.TryGetValue(expressionListName, out value) ? value as List<object> : null;
        if (expressionNames == null)
            throw new M2ModelException("MODEL_READ_FAILED", "F11 target feature has no expression membership list");
        List<object> retained = new List<object>();
        foreach (object expressionValue in expressionNames)
        {
            string expressionName = Convert.ToString(expressionValue, CultureInfo.InvariantCulture);
            if (!selectedNames.Contains(expressionName)) retained.Add(expressionValue);
        }
        featureRecord[expressionListName] = retained;
    }

    private static HashSet<string> Ug11RefConvChangedExpressionNames(
        List<Ug11SketchReferenceConversionObjectState> objects)
    {
        HashSet<string> result = new HashSet<string>(StringComparer.Ordinal);
        if (objects == null) return result;
        foreach (Ug11SketchReferenceConversionObjectState item in objects)
        {
            if (item == null || !item.WillChange || !String.Equals(item.Kind, "dimension", StringComparison.Ordinal)) continue;
            if (String.IsNullOrEmpty(item.ExpressionName))
                throw new M2ModelException("UNSUPPORTED_DIMENSION",
                    "a changing F11 dimension has no expression name for feature membership verification");
            result.Add(item.ExpressionName);
        }
        return result;
    }

    private static HashSet<string> Ug11RefConvChangedExpressionNamesFormC(
        List<Ug11SketchReferenceConversionObjectState> objects)
    {
        HashSet<string> result = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in Ug11RefConvChangedExpressionNames(objects))
            result.Add(name.Normalize(NormalizationForm.FormC));
        return result;
    }

    private static Dictionary<string, object> Ug11RefConvScrubbedSemanticTree(
        Dictionary<string, object> snapshot, out Dictionary<string, double?> volumes)
    {
        Ug11InventoryRevision.SemanticProjection(snapshot, out volumes);
        Dictionary<string, object> copy = Ug11RefConvDeepClone(snapshot) as Dictionary<string, object>;
        if (copy == null)
            throw new M2ModelException("MODEL_READ_FAILED", "F11 semantic snapshot could not be cloned");
        Ug11RefConvScrubSemanticVolatileFields(copy);
        return copy;
    }

    private static void Ug11RefConvScrubSemanticVolatileFields(Dictionary<string, object> snapshot)
    {
        snapshot.Remove("revision_id");
        snapshot.Remove("revision_scope");
        snapshot.Remove("inventory_changed_since_previous_read");
        snapshot.Remove("read_effects");
        List<object> bodies = Ug11RefConvSnapshotList(snapshot, "bodies");
        foreach (object value in bodies)
        {
            Dictionary<string, object> body = value as Dictionary<string, object>;
            if (body == null)
                throw new M2ModelException("MODEL_READ_FAILED", "F11 semantic body inventory contains an invalid record");
            body["volume_mm3"] = null;
        }
    }

    // Trap C: UG11 ug11-read-inventory-v1 normalization (includes expression_rhs, uses features[].expression_ids,
    // no top-level dependencies array, and scrubs volatile fields + body volumes identically to Ug11InventoryRevision).
    private static Dictionary<string, object> Ug11RefConvSemanticProjectionTree(Dictionary<string, object> snapshot,
        string sketchId, string targetFeatureId, List<Ug11SketchReferenceConversionObjectState> objects)
    {
        Dictionary<string, object> copy = Ug11RefConvDeepClone(snapshot) as Dictionary<string, object>;
        if (copy == null)
            throw new M2ModelException("MODEL_READ_FAILED", "F11 semantic snapshot could not be normalized");
        if (String.IsNullOrEmpty(targetFeatureId))
            throw new M2ModelException("MODEL_READ_FAILED", "F11 target Sketch feature identity is missing");

        HashSet<string> selectedCurves = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> selectedDimensions = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> promotedDimensions = Ug11RefConvPromotionDimensionIds(objects);
        if (objects != null)
        {
            foreach (Ug11SketchReferenceConversionObjectState item in objects)
            {
                if (item.Kind == "curve") selectedCurves.Add(item.Id);
                else if (item.Kind == "dimension") selectedDimensions.Add(item.Id);
            }
        }

        List<object> sketches = Ug11RefConvSnapshotList(copy, "sketches");
        Dictionary<string, object> target = null;
        foreach (object value in sketches)
        {
            Dictionary<string, object> item = value as Dictionary<string, object>;
            if (item == null) continue;
            if (!String.Equals(Convert.ToString(item["journal_id"], CultureInfo.InvariantCulture), sketchId, StringComparison.Ordinal))
                continue;
            if (target != null)
                throw new M2ModelException("AMBIGUOUS_SKETCH", "F11 semantic snapshot contains a duplicate target Sketch");
            target = item;
        }
        if (target == null)
            throw new M2ModelException("SKETCH_NOT_FOUND", "F11 semantic snapshot has no target Sketch record");
        target.Remove("status");
        target.Remove("degrees_of_freedom");

        List<object> geometry = target.ContainsKey("geometry") ? target["geometry"] as List<object> : null;
        if (geometry == null)
            throw new M2ModelException("MODEL_READ_FAILED", "F11 semantic snapshot has no Sketch geometry list");
        foreach (object value in geometry)
        {
            Dictionary<string, object> item = value as Dictionary<string, object>;
            if (item == null) continue;
            string id = Convert.ToString(item["journal_id"], CultureInfo.InvariantCulture);
            if (!selectedCurves.Contains(id)) continue;
            item.Remove("reference_status");
            item.Remove("reference_status_value");
            item.Remove("reference_curve_solver_semantics");
        }

        List<object> constraints = target.ContainsKey("constraints") ? target["constraints"] as List<object> : null;
        if (constraints == null)
            throw new M2ModelException("MODEL_READ_FAILED", "F11 semantic snapshot has no Sketch constraints list");
        foreach (object value in constraints)
        {
            Dictionary<string, object> item = value as Dictionary<string, object>;
            if (item == null) continue;
            string id = Convert.ToString(item["journal_id"], CultureInfo.InvariantCulture);
            if (!selectedDimensions.Contains(id)) continue;
            item.Remove("dimension_state");
            item.Remove("is_driving");
            item.Remove("solver_participation");
            if (promotedDimensions.Contains(id))
            {
                item.Remove("value");
                item.Remove("expression_value");
                item.Remove("expression_rhs");
                item.Remove("semantic_key");
            }
        }

        Ug11RefConvNormalizeSemanticFeatureExpressionMembership(copy, targetFeatureId,
            Ug11RefConvChangedExpressionNamesFormC(objects));
        Ug11RefConvNormalizePromotedExpressions(copy, objects);

        Dictionary<string, double?> ignoredVolumes;
        Ug11InventoryRevision.SemanticProjection(copy, out ignoredVolumes);
        Ug11RefConvScrubSemanticVolatileFields(copy);
        return copy;
    }

    private static void Ug11RefConvNormalizeSemanticFeatureExpressionMembership(
        Dictionary<string, object> snapshot, string targetFeatureId, HashSet<string> selectedExpressionNamesFormC)
    {
        if (snapshot == null || String.IsNullOrEmpty(targetFeatureId))
            throw new M2ModelException("MODEL_READ_FAILED", "F11 semantic feature membership projection requires a target feature");
        if (selectedExpressionNamesFormC == null || selectedExpressionNamesFormC.Count == 0) return;

        List<object> features = Ug11RefConvSnapshotList(snapshot, "features");
        int featureMatches = 0;
        foreach (object value in features)
        {
            Dictionary<string, object> feature = value as Dictionary<string, object>;
            if (feature == null)
                throw new M2ModelException("MODEL_READ_FAILED", "F11 semantic feature inventory contains an invalid record");
            object idValue;
            if (!feature.TryGetValue("journal_id", out idValue) ||
                !String.Equals(Convert.ToString(idValue, CultureInfo.InvariantCulture), targetFeatureId, StringComparison.Ordinal))
                continue;
            featureMatches++;
            object expressionValue;
            List<object> expressionIds = feature.TryGetValue("expression_ids", out expressionValue)
                ? expressionValue as List<object> : null;
            if (expressionIds == null)
                throw new M2ModelException("MODEL_READ_FAILED", "target Sketch feature has no expression_ids list");
            List<object> retained = new List<object>();
            foreach (object expressionIdValue in expressionIds)
            {
                string expressionId = Convert.ToString(expressionIdValue, CultureInfo.InvariantCulture);
                if (!selectedExpressionNamesFormC.Contains(expressionId)) retained.Add(expressionIdValue);
            }
            feature["expression_ids"] = retained;
        }
        if (featureMatches != 1)
            throw new M2ModelException("MODEL_READ_FAILED",
                "F11 semantic feature inventory does not contain one target Sketch feature");
    }

    private static string Ug11RefConvExpressionProjection(Dictionary<string, object> snapshot,
        List<Ug11SketchReferenceConversionObjectState> objects)
    {
        Dictionary<string, object> copy = Ug11RefConvDeepClone(snapshot) as Dictionary<string, object>;
        if (copy == null)
            throw new M2ModelException("MODEL_READ_FAILED", "F11 expression snapshot could not be normalized");
        Ug11RefConvNormalizePromotedExpressions(copy, objects);
        return M2Json.CanonicalText(Ug11RefConvSnapshotList(copy, "expressions"));
    }

    private static void Ug11RefConvNormalizePromotedExpressions(Dictionary<string, object> snapshot,
        List<Ug11SketchReferenceConversionObjectState> objects)
    {
        HashSet<string> expressionIds = Ug11RefConvPromotionExpressionIds(objects);
        if (expressionIds.Count == 0) return;
        List<object> expressions = Ug11RefConvSnapshotList(snapshot, "expressions");
        HashSet<string> found = new HashSet<string>(StringComparer.Ordinal);
        foreach (object value in expressions)
        {
            Dictionary<string, object> expression = value as Dictionary<string, object>;
            if (expression == null)
                throw new M2ModelException("MODEL_READ_FAILED", "F11 expression inventory contains an invalid record");
            object idValue;
            string id = expression.TryGetValue("journal_id", out idValue)
                ? Convert.ToString(idValue, CultureInfo.InvariantCulture) : null;
            if (id == null || !expressionIds.Contains(id)) continue;
            expression.Remove("right_hand_side");
            expression.Remove("value");
            found.Add(id);
        }
        if (!found.SetEquals(expressionIds))
            throw new M2ModelException("MODEL_READ_FAILED",
                "F11 selected expression was missing from the Part expression inventory");
    }

    private static bool Ug11RefConvFeatureExpressionMembershipMatches(
        string targetFeatureTag, string targetFeatureId,
        Dictionary<string, Ug11RefConvFeatureState> featuresBefore,
        Dictionary<string, Ug11RefConvFeatureState> featuresAfter,
        Dictionary<string, object> semanticBefore, Dictionary<string, object> semanticAfter,
        List<Ug11SketchReferenceConversionObjectState> objects,
        out Dictionary<string, object> evidence)
    {
        bool valid = !String.IsNullOrEmpty(targetFeatureTag) && !String.IsNullOrEmpty(targetFeatureId) &&
            featuresBefore != null && featuresAfter != null && semanticBefore != null && semanticAfter != null && objects != null;
        bool featureBeforeValid, featureAfterValid, semanticBeforeValid, semanticAfterValid;
        Dictionary<string, int> featureBefore = Ug11RefConvFeatureExpressionCounts(featuresBefore, out featureBeforeValid);
        Dictionary<string, int> featureAfter = Ug11RefConvFeatureExpressionCounts(featuresAfter, out featureAfterValid);
        Dictionary<string, int> semanticBeforeCounts = Ug11RefConvSemanticFeatureExpressionCounts(semanticBefore, out semanticBeforeValid);
        Dictionary<string, int> semanticAfterCounts = Ug11RefConvSemanticFeatureExpressionCounts(semanticAfter, out semanticAfterValid);
        valid = valid && featureBeforeValid && featureAfterValid && semanticBeforeValid && semanticAfterValid;

        List<object> selectedRecords = new List<object>();
        HashSet<string> selectedChangedFeatureKeys = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> selectedChangedSemanticKeys = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> seenChangedExpressionNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (Ug11SketchReferenceConversionObjectState item in objects ?? new List<Ug11SketchReferenceConversionObjectState>())
        {
            if (item == null || !String.Equals(item.Kind, "dimension", StringComparison.Ordinal)) continue;
            if (String.IsNullOrEmpty(item.ExpressionName))
            {
                valid = false;
                selectedRecords.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "object_id", item.Id }, { "status", "MISSING_EXPRESSION_IDENTITY" }
                });
                continue;
            }

            string normalizedName = item.ExpressionName.Normalize(NormalizationForm.FormC);
            string featureKey = Ug11RefConvMembershipKey(targetFeatureTag, item.ExpressionName);
            string semanticKey = Ug11RefConvMembershipKey(targetFeatureId, normalizedName);
            int beforeFeatureCount = Ug11RefConvCount(featureBefore, featureKey);
            int afterFeatureCount = Ug11RefConvCount(featureAfter, featureKey);
            int beforeSemanticCount = Ug11RefConvCount(semanticBeforeCounts, semanticKey);
            int afterSemanticCount = Ug11RefConvCount(semanticAfterCounts, semanticKey);

            int expectedBefore = String.Equals(item.StateBefore, "active", StringComparison.Ordinal) ? 1 :
                String.Equals(item.StateBefore, "reference", StringComparison.Ordinal) ? 0 : -1;
            int expectedAfter = item.WillChange
                ? (String.Equals(item.ExpectedAfter, "active", StringComparison.Ordinal) ? 1 :
                    String.Equals(item.ExpectedAfter, "reference", StringComparison.Ordinal) ? 0 : -1)
                : beforeFeatureCount;
            bool baselineMatchesState = expectedBefore >= 0 && beforeFeatureCount == expectedBefore &&
                beforeSemanticCount == expectedBefore;
            bool afterMatchesPolicy = expectedAfter >= 0 && afterFeatureCount == expectedAfter &&
                afterSemanticCount == expectedAfter;
            bool featureSemanticConsistent = beforeFeatureCount == beforeSemanticCount &&
                afterFeatureCount == afterSemanticCount;
            if (!baselineMatchesState || !afterMatchesPolicy || !featureSemanticConsistent) valid = false;

            if (item.WillChange)
            {
                if (!seenChangedExpressionNames.Add(item.ExpressionName)) valid = false;
                selectedChangedFeatureKeys.Add(featureKey);
                selectedChangedSemanticKeys.Add(semanticKey);
            }
            selectedRecords.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "object_id", item.Id }, { "constraint_tag", item.Tag },
                { "expression_name", item.ExpressionName }, { "expression_journal_id", item.ExpressionId },
                { "state_before", item.StateBefore }, { "expected_after", item.ExpectedAfter },
                { "will_change", item.WillChange },
                { "feature_membership_before_count", beforeFeatureCount },
                { "feature_membership_after_count", afterFeatureCount },
                { "semantic_feature_membership_before_count", beforeSemanticCount },
                { "semantic_feature_membership_after_count", afterSemanticCount },
                { "expected_feature_membership_before_count", expectedBefore },
                { "expected_feature_membership_after_count", expectedAfter },
                { "baseline_matches_native_state", baselineMatchesState },
                { "after_matches_native_policy", afterMatchesPolicy },
                { "feature_semantic_membership_consistent", featureSemanticConsistent }
            });
        }

        List<object> featureDiffs = Ug11RefConvCountDiffs(featureBefore, featureAfter, selectedChangedFeatureKeys);
        List<object> semanticDiffs = Ug11RefConvCountDiffs(semanticBeforeCounts, semanticAfterCounts, selectedChangedSemanticKeys);
        bool nonSelectedFeatureMembershipPreserved = featureDiffs.Count == 0;
        bool nonSelectedSemanticMembershipPreserved = semanticDiffs.Count == 0;
        valid = valid && nonSelectedFeatureMembershipPreserved && nonSelectedSemanticMembershipPreserved;
        evidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "target_feature_tag", targetFeatureTag },
            { "target_feature_journal_id", targetFeatureId },
            { "selected_dimension_expression_membership", selectedRecords },
            { "changed_selected_expression_pair_count", selectedChangedFeatureKeys.Count },
            { "non_selected_feature_expression_membership_preserved", nonSelectedFeatureMembershipPreserved },
            { "non_selected_feature_expression_diffs", featureDiffs },
            { "non_selected_semantic_expression_membership_preserved", nonSelectedSemanticMembershipPreserved },
            { "non_selected_semantic_expression_diffs", semanticDiffs },
            { "feature_inventory_valid", featureBeforeValid && featureAfterValid },
            { "semantic_inventory_valid", semanticBeforeValid && semanticAfterValid },
            { "membership_matches_expected", valid }
        };
        return valid;
    }

    private static Dictionary<string, int> Ug11RefConvFeatureExpressionCounts(
        Dictionary<string, Ug11RefConvFeatureState> features, out bool valid)
    {
        Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);
        valid = features != null;
        if (features == null) return counts;
        foreach (Ug11RefConvFeatureState feature in features.Values)
        {
            if (feature == null || String.IsNullOrEmpty(feature.Tag) || feature.ExpressionNames == null)
            {
                valid = false;
                continue;
            }
            foreach (string expressionName in feature.ExpressionNames)
            {
                if (String.IsNullOrEmpty(expressionName))
                {
                    valid = false;
                    continue;
                }
                string key = Ug11RefConvMembershipKey(feature.Tag, expressionName);
                int count;
                counts.TryGetValue(key, out count);
                counts[key] = count + 1;
            }
        }
        return counts;
    }

    private static Dictionary<string, int> Ug11RefConvSemanticFeatureExpressionCounts(
        Dictionary<string, object> snapshot, out bool valid)
    {
        Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);
        valid = snapshot != null;
        if (snapshot == null) return counts;
        List<object> features;
        try { features = Ug11RefConvSnapshotList(snapshot, "features"); }
        catch { valid = false; return counts; }
        foreach (object value in features)
        {
            Dictionary<string, object> feature = value as Dictionary<string, object>;
            object idValue, exprIdsValue;
            if (feature == null || !feature.TryGetValue("journal_id", out idValue) ||
                !feature.TryGetValue("expression_ids", out exprIdsValue))
            {
                valid = false;
                continue;
            }
            string featureId = Convert.ToString(idValue, CultureInfo.InvariantCulture);
            List<object> exprIds = exprIdsValue as List<object>;
            if (String.IsNullOrEmpty(featureId) || exprIds == null)
            {
                valid = false;
                continue;
            }
            foreach (object exprObj in exprIds)
            {
                string exprId = Convert.ToString(exprObj, CultureInfo.InvariantCulture);
                if (String.IsNullOrEmpty(exprId))
                {
                    valid = false;
                    continue;
                }
                string key = Ug11RefConvMembershipKey(featureId, exprId);
                int count;
                counts.TryGetValue(key, out count);
                counts[key] = count + 1;
            }
        }
        return counts;
    }

    private static List<object> Ug11RefConvCountDiffs(Dictionary<string, int> before,
        Dictionary<string, int> after, HashSet<string> allowedKeys)
    {
        List<object> result = new List<object>();
        HashSet<string> keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in before.Keys) keys.Add(key);
        foreach (string key in after.Keys) keys.Add(key);
        foreach (string key in keys)
        {
            if (allowedKeys != null && allowedKeys.Contains(key)) continue;
            int beforeCount = Ug11RefConvCount(before, key);
            int afterCount = Ug11RefConvCount(after, key);
            if (beforeCount == afterCount) continue;
            result.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "membership_key", key }, { "before_count", beforeCount }, { "after_count", afterCount }
            });
        }
        return result;
    }

    private static string Ug11RefConvMembershipKey(string ownerKey, string expressionName)
    {
        return (ownerKey == null ? "" : ownerKey.Length.ToString(CultureInfo.InvariantCulture)) + ":" +
            (ownerKey ?? "") + (expressionName == null ? "" : expressionName.Length.ToString(CultureInfo.InvariantCulture)) + ":" +
            (expressionName ?? "");
    }

    private static int Ug11RefConvCount(Dictionary<string, int> counts, string key)
    {
        int value;
        return counts != null && key != null && counts.TryGetValue(key, out value) ? value : 0;
    }

    private static string CaptureUg11RefConvDimensionAssociations(Part part,
        List<Ug11SketchReferenceConversionObjectState> selectedObjects)
    {
        if (part == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Work Part is unavailable during F11 dimension association capture");
        Sketch[] sketches = part.Sketches.ToArray();
        if (sketches == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Sketch inventory returned null during F11 dimension association capture");

        List<Dictionary<string, object>> records = new List<Dictionary<string, object>>();
        HashSet<string> seenConstraints = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> selectedDimensionTags = new HashSet<string>(StringComparer.Ordinal);
        if (selectedObjects != null)
        {
            foreach (Ug11SketchReferenceConversionObjectState selected in selectedObjects)
            {
                if (selected == null || !String.Equals(selected.Kind, "dimension", StringComparison.Ordinal)) continue;
                if (String.IsNullOrEmpty(selected.Tag) || !selectedDimensionTags.Add(selected.Tag))
                    throw new M2ModelException("INVALID_REQUEST", "F11 selected dimension Tag is missing or duplicated");
            }
        }

        foreach (Sketch sketch in sketches)
        {
            if (sketch == null)
                throw new M2ModelException("UNSUPPORTED_MODEL", "Sketch inventory contains null during F11 dimension association capture");
            HashSet<Tag> seenInSketch = new HashSet<Tag>();
            foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
            {
                if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
                SketchConstraint[] constraints = sketch.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type);
                if (constraints == null)
                    throw new M2ModelException("MODEL_READ_FAILED", "Sketch constraints returned null during F11 dimension association capture");
                foreach (SketchConstraint item in constraints)
                {
                    SketchDimensionalConstraint dimension = item as SketchDimensionalConstraint;
                    if (dimension == null) continue;
                    if (!seenInSketch.Add(dimension.Tag)) continue;
                    string constraintTag = dimension.Tag.ToString();
                    if (String.IsNullOrEmpty(constraintTag) || !seenConstraints.Add(constraintTag))
                        throw new M2ModelException("MODEL_READ_FAILED",
                            "dimensional constraint Tag is missing or duplicated during F11 association capture");
                    if (dimension.OwningPart == null || dimension.OwningPart.Tag != part.Tag || dimension.IsOccurrence)
                        throw new M2ModelException("UNSUPPORTED_DIMENSION",
                            "F11 cannot prove a dimensional constraint's same-part ownership");
                    Dimension associated = dimension.AssociatedDimension;
                    Expression expression = dimension.AssociatedExpression;
                    bool selected = selectedDimensionTags.Contains(constraintTag);
                    if (associated == null || associated.OwningPart == null ||
                        associated.OwningPart.Tag != part.Tag || associated.IsOccurrence)
                        throw new M2ModelException("UNSUPPORTED_DIMENSION",
                            "F11 cannot prove a dimensional constraint's same-part Sketch Dimension association");
                    if (selected && expression == null)
                        throw new M2ModelException("UNSUPPORTED_DIMENSION",
                            "selected F11 HorizontalDim/VerticalDim requires its native AssociatedExpression");

                    Sketch.DimensionGeometry[] dimensionGeometry = dimension.GetDimensionGeometry();
                    if (dimensionGeometry == null)
                        throw new M2ModelException("MODEL_READ_FAILED", "F11 dimension operands returned null");
                    List<object> operands = new List<object>();
                    foreach (Sketch.DimensionGeometry operand in dimensionGeometry)
                    {
                        if (operand.Geometry == null || operand.Geometry.OwningPart == null ||
                            operand.Geometry.OwningPart.Tag != part.Tag || operand.Geometry.IsOccurrence)
                            throw new M2ModelException("UNSUPPORTED_DIMENSION",
                                "F11 dimensional operand is not a same-part native Sketch object");
                        operands.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "geometry_tag", operand.Geometry.Tag.ToString() },
                            { "geometry_journal_id", Ug11P2ReadSupport.RequiredJournalId(operand.Geometry, "F11 dimension operand") },
                            { "geometry_type", operand.Geometry.GetType().Name },
                            { "association", operand.AssocType.ToString() },
                            { "association_value", Convert.ToString(operand.AssocValue, CultureInfo.InvariantCulture) }
                        });
                    }
                    Dictionary<string, object> expressionFlags = null;
                    if (expression != null)
                    {
                        if (expression.OwningPart == null || expression.OwningPart.Tag != part.Tag)
                            throw new M2ModelException("UNSUPPORTED_DIMENSION",
                                "dimensional AssociatedExpression is not owned by the bound Work Part");
                        expressionFlags = new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "is_measurement_expression", expression.IsMeasurementExpression },
                            { "is_geometric_expression", expression.IsGeometricExpression },
                            { "is_no_edit", expression.IsNoEdit },
                            { "is_no_update", expression.IsNoUpdate },
                            { "is_user_locked", expression.IsUserLocked },
                            { "is_interpart_expression", expression.IsInterpartExpression }
                        };
                    }
                    records.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "sketch_tag", sketch.Tag.ToString() },
                        { "constraint_tag", constraintTag },
                        { "constraint_journal_id", Ug11P2ReadSupport.RequiredJournalId(dimension, "F11 dimensional constraint") },
                        { "constraint_type", dimension.ConstraintType.ToString() },
                        { "associated_dimension_tag", associated.Tag.ToString() },
                        { "associated_dimension_journal_id", Ug11P2ReadSupport.RequiredJournalId(associated, "F11 AssociatedDimension") },
                        { "associated_dimension_type", associated.GetType().Name },
                        { "associated_dimension_owner_part_tag", associated.OwningPart.Tag.ToString() },
                        { "expression_present", expression != null },
                        { "expression_tag", expression == null ? null : expression.Tag.ToString() },
                        { "expression_journal_id", expression == null ? null : Ug11P2ReadSupport.RequiredJournalId(expression, "F11 dimension expression") },
                        { "expression_name", expression == null ? null : expression.Name },
                        { "expression_units", expression == null || expression.Units == null ? null : expression.Units.Abbreviation },
                        { "expression_flags", expressionFlags },
                        { "dimension_operands", operands }
                    });
                }
            }
        }
        foreach (string selectedTag in selectedDimensionTags)
            if (!seenConstraints.Contains(selectedTag))
                throw new M2ModelException("MODEL_READ_FAILED",
                    "an explicitly selected F11 dimension is missing from the native constraint inventory");
        records.Sort(delegate(Dictionary<string, object> left, Dictionary<string, object> right)
        {
            return String.CompareOrdinal(Convert.ToString(left["constraint_tag"], CultureInfo.InvariantCulture),
                Convert.ToString(right["constraint_tag"], CultureInfo.InvariantCulture));
        });
        List<object> output = new List<object>(records.Count);
        for (int i = 0; i < records.Count; i++) output.Add(records[i]);
        return M2Json.CanonicalText(output);
    }

    // Trap B: Reading CreateProjectBuilder(cprojFeature) marks clean UG11 parts modified and creates
    // transient Section output Tags. Batch all CPROJ inspections inside ONE ReadWithUndoMark call
    // (skipping ReadWithUndoMark entirely when there are no CPROJ features) and compare Tag-independent
    // structured section output geometry/count (allowing Spline ULP tolerance via Ug11RefConvValuesEqual).
    private static List<object> CaptureUg11RefConvSourceAssociations(Part part, UFSession uf,
        Dictionary<string, Ug11RefConvFeatureState> featureStates)
    {
        if (part == null || uf == null || featureStates == null)
            throw new M2ModelException("MODEL_READ_FAILED", "F11 source association capture requires a Part, UF session and feature inventory");
        List<Ug11RefConvFeatureState> cprojFeatures = new List<Ug11RefConvFeatureState>();
        foreach (Ug11RefConvFeatureState feature in featureStates.Values)
        {
            if (String.Equals(feature.Type, "CPROJ", StringComparison.OrdinalIgnoreCase))
                cprojFeatures.Add(feature);
        }
        if (cprojFeatures.Count == 0) return new List<object>();
        cprojFeatures.Sort(delegate(Ug11RefConvFeatureState left, Ug11RefConvFeatureState right)
        {
            return String.CompareOrdinal(left.Tag, right.Tag);
        });

        return Ug11P2ReadSupport.ReadWithUndoMark(part, "M3_ANALYSIS_STATE_UNKNOWN",
            delegate
            {
                List<object> records = new List<object>(cprojFeatures.Count);
                foreach (Ug11RefConvFeatureState cprojFeature in cprojFeatures)
                {
                    SketchProjectBuilder builder = null;
                    List<IDisposable> transients = new List<IDisposable>();
                    Exception operationException = null;
                    Exception cleanupException = null;
                    Dictionary<string, object> record = null;
                    try
                    {
                        builder = part.Sketches.CreateProjectBuilder(cprojFeature.Feature);
                        if (builder == null || builder.Section == null)
                            throw new M2ModelException("SOURCE_ASSOCIATION_UNVERIFIED",
                                "UG11 returned no editing builder or source Section for committed CPROJ feature");
                        bool associativity = builder.Associativity;
                        bool projectAsDumbFixedCurves = builder.ProjectAsDumbFixedCurves;

                        SectionData[] sections;
                        builder.Section.GetSectionData(out sections);
                        if (sections != null)
                        {
                            foreach (SectionData section in sections)
                                if (section != null) transients.Add(section);
                        }
                        if (sections == null)
                            throw new M2ModelException("SOURCE_ASSOCIATION_UNVERIFIED",
                                "committed CPROJ SectionData returned null");
                        List<string> sourceTags = new List<string>();
                        List<Dictionary<string, object>> sourceElements = new List<Dictionary<string, object>>();
                        foreach (SectionData section in sections)
                        {
                            if (section == null)
                                throw new M2ModelException("SOURCE_ASSOCIATION_UNVERIFIED",
                                    "committed CPROJ SectionData contains null");
                            SectionElementData[] elements;
                            section.GetSectionElementsData(out elements);
                            if (elements != null)
                            {
                                foreach (SectionElementData elementData in elements)
                                    if (elementData != null) transients.Add(elementData);
                            }
                            if (elements == null)
                                throw new M2ModelException("SOURCE_ASSOCIATION_UNVERIFIED",
                                    "committed CPROJ SectionElementsData returned null");
                            foreach (SectionElementData elementData in elements)
                            {
                                if (elementData == null)
                                    throw new M2ModelException("SOURCE_ASSOCIATION_UNVERIFIED",
                                        "committed CPROJ SectionElementData contains null");
                                DisplayableObject element, startConnector, endConnector;
                                Point3d startPoint, endPoint;
                                elementData.GetSectionElementData1(out element, out startConnector,
                                    out startPoint, out endConnector, out endPoint);
                                NXObject source = element as NXObject;
                                if (source == null)
                                    throw new M2ModelException("SOURCE_ASSOCIATION_UNVERIFIED",
                                        "committed CPROJ Section element is not a native NXObject");
                                string srcTag = source.Tag.ToString();
                                string srcId = Ug11P2ReadSupport.RequiredJournalId(source, "committed CPROJ Section source");
                                sourceTags.Add(srcTag);
                                sourceElements.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                                {
                                    { "source_tag", srcTag },
                                    { "source_id", srcId },
                                    { "source_type", source.GetType().Name },
                                    { "start_connector_tag", startConnector == null ? null : startConnector.Tag.ToString() },
                                    { "end_connector_tag", endConnector == null ? null : endConnector.Tag.ToString() },
                                    { "start_point_mm", Ug11P2ReadSupport.PointList(startPoint) },
                                    { "end_point_mm", Ug11P2ReadSupport.PointList(endPoint) }
                                });
                            }
                        }
                        sourceTags.Sort(StringComparer.Ordinal);
                        sourceElements.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
                        {
                            return String.CompareOrdinal(M2Json.CanonicalText(a), M2Json.CanonicalText(b));
                        });
                        List<object> sourceElementObjects = new List<object>(sourceElements.Count);
                        for (int i = 0; i < sourceElements.Count; i++) sourceElementObjects.Add(sourceElements[i]);

                        NXObject[] sectionOutputs;
                        builder.Section.GetOutputCurves(out sectionOutputs);
                        if (sectionOutputs == null)
                            throw new M2ModelException("SOURCE_ASSOCIATION_UNVERIFIED",
                                "committed CPROJ Section output curves returned null");
                        List<Dictionary<string, object>> outputGeometries =
                            new List<Dictionary<string, object>>(sectionOutputs.Length);
                        foreach (NXObject output in sectionOutputs)
                        {
                            if (output == null)
                                throw new M2ModelException("SOURCE_ASSOCIATION_UNVERIFIED",
                                    "committed CPROJ Section output contains null");
                            outputGeometries.Add(Ug11RefConvTagIndependentCurveDefinition(output, uf));
                        }
                        outputGeometries.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
                        {
                            return String.CompareOrdinal(M2Json.CanonicalText(a), M2Json.CanonicalText(b));
                        });
                        List<object> outputGeometryObjects = new List<object>(outputGeometries.Count);
                        for (int i = 0; i < outputGeometries.Count; i++) outputGeometryObjects.Add(outputGeometries[i]);

                        record = new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "feature_tag", cprojFeature.Tag },
                            { "feature_journal_id", cprojFeature.Id },
                            { "associativity", associativity },
                            { "project_as_dumb_fixed_curves", projectAsDumbFixedCurves },
                            { "source_tags", Ug11P2ReadSupport.ObjectStrings(sourceTags) },
                            { "source_elements", sourceElementObjects },
                            { "section_output_curve_count", sectionOutputs.Length },
                            { "section_output_geometries", outputGeometryObjects }
                        };
                    }
                    catch (Exception ex) { operationException = ex; }
                    finally
                    {
                        for (int i = transients.Count - 1; i >= 0; i--)
                        {
                            try { transients[i].Dispose(); }
                            catch (Exception ex) { if (cleanupException == null) cleanupException = ex; }
                        }
                        if (builder != null)
                        {
                            try { builder.Destroy(); }
                            catch (Exception ex) { if (cleanupException == null) cleanupException = ex; }
                        }
                    }
                    if (operationException != null) ExceptionDispatchInfo.Capture(operationException).Throw();
                    if (cleanupException != null)
                        throw new M2ModelException("SOURCE_ASSOCIATION_UNVERIFIED",
                            "committed CPROJ Section transients or builder could not be destroyed (" + cleanupException.GetType().Name + ")");
                    records.Add(record);
                }
                return records;
            });
    }

    private static Dictionary<string, object> Ug11RefConvTagIndependentCurveDefinition(NXObject obj, UFSession uf)
    {
        if (obj is Line || obj is Arc || obj is Ellipse || obj is Spline)
        {
            Dictionary<string, object> pure = Ug11RefConvPureGeometryDefinition(obj);
            pure["object_type"] = obj.GetType().Name;
            pure["length_mm"] = Ug11P2ReadSupport.CleanZero(((Curve)obj).GetLength());
            return pure;
        }

        Dictionary<string, object> def = new Dictionary<string, object>(StringComparer.Ordinal);
        def["object_type"] = obj.GetType().Name;
        IntPtr evaluator = IntPtr.Zero;
        try
        {
            uf.Eval.Initialize2(obj.Tag, out evaluator);
            if (evaluator == IntPtr.Zero)
                throw new M2ModelException("SOURCE_ASSOCIATION_UNVERIFIED",
                    "UF curve evaluator unavailable for CPROJ Section output");
            double[] limits = new double[2];
            uf.Eval.AskLimits(evaluator, limits);
            List<object> samples = new List<object>(5);
            for (int i = 0; i <= 4; i++)
            {
                double t = limits[0] + (limits[1] - limits[0]) * i / 4.0;
                double[] pt = new double[3];
                uf.Eval.Evaluate(evaluator, 0, t, pt, new double[0]);
                samples.Add(Ug11P2ReadSupport.NumberList(pt));
            }
            def["limits"] = Ug11P2ReadSupport.NumberList(limits);
            def["samples"] = samples;
            return def;
        }
        finally
        {
            if (evaluator != IntPtr.Zero)
            {
                try { uf.Eval.Free(evaluator); } catch { }
            }
        }
    }

    private static bool Ug11RefConvMatchesPrepare(Ug11SketchReferenceConversionPlan plan,
        Ug11SketchReferenceConversionLiveState current,
        out Dictionary<string, object> evidence, out string staleCode)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        bool bodies = Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, current.Volumes) &&
            StringDictionariesEqual(plan.BodySignaturesBefore, current.BodySignatures);
        bool semantic = Ug11RefConvValuesEqual(plan.SemanticBeforeTree, current.SemanticTree,
            Ug11RefConvGeomAbsTolMm, Ug11RefConvGeomRelTol);
        bool geometry = Ug11RefConvValuesEqual(plan.FullGeometryBefore, current.FullGeometry,
            Ug11RefConvGeomAbsTolMm, Ug11RefConvGeomRelTol) &&
            Ug11RefConvPureGeometryMapsEqual(plan.GeometryBefore, current.Geometry);
        bool constraints = Ug11RefConvConstraintMapsEqual(plan.ConstraintsBefore, current.Constraints, null, null);
        bool frames = Ug11OffsetStringMapsEqual(plan.FramesBefore, current.Frames);
        bool references = Ug11OffsetIntMapsEqual(plan.ReferenceStatesBefore, current.ReferenceStates);
        bool dimensionAssociations = String.Equals(plan.DimensionAssociationsBefore, current.DimensionAssociations, StringComparison.Ordinal);
        bool sourceAssociations = Ug11RefConvValuesEqual(plan.SourceAssociationsTreeBefore,
            current.SourceAssociationsTree, Ug11RefConvGeomAbsTolMm, Ug11RefConvGeomRelTol);
        bool history = String.Equals(plan.HistoryBefore, current.History, StringComparison.Ordinal);
        bool features = String.Equals(plan.FeatureInventoryBefore, current.FeatureInventory, StringComparison.Ordinal) &&
            Ug11RefConvStringListsEqual(plan.FeatureOrderTagsBefore, current.FeatureOrderTags);
        bool expressions = String.Equals(plan.ExpressionsBefore, current.Expressions, StringComparison.Ordinal);
        bool curves = Ug11RefConvCurveInventoriesEqual(plan.CurveInventoryBefore, current.CurveInventory);
        bool helpers = PatternHelperTagInventoriesEqual(plan.HelperTagsBefore, current.HelperTags);
        bool dirty = plan.DirtyBefore == current.Dirty;
        bool active = String.Equals(plan.ActiveSketchTagBefore, current.ActiveSketchTag, StringComparison.Ordinal);

        evidence["semantic_matches_prepare"] = semantic;
        evidence["geometry_matches_prepare"] = geometry;
        evidence["constraints_match_prepare"] = constraints;
        evidence["frames_match_prepare"] = frames;
        evidence["reference_status_matches_prepare"] = references;
        evidence["dimension_associations_match_prepare"] = dimensionAssociations;
        evidence["source_associations_match_prepare"] = sourceAssociations;
        evidence["history_matches_prepare"] = history;
        evidence["features_match_prepare"] = features;
        evidence["expressions_match_prepare"] = expressions;
        evidence["global_curve_inventory_matches_prepare"] = curves;
        evidence["helper_inventory_matches_prepare"] = helpers;
        evidence["bodies_match_prepare"] = bodies;
        evidence["dirty_matches_prepare"] = dirty;
        evidence["active_sketch_matches_prepare"] = active;
        staleCode = (!bodies || !geometry) ? "STALE_GEOMETRY" : "STALE_PLAN";
        return semantic && geometry && constraints && frames && references && dimensionAssociations &&
            sourceAssociations && history && features && expressions && curves && helpers && bodies && dirty && active;
    }

    private static void Ug11RefConvCaptureAfter(Ug11SketchReferenceConversionPlan plan,
        Ug11SketchReferenceConversionLiveState live)
    {
        plan.DirtyAfter = live.Dirty;
        plan.DirtyAfterCaptured = true;
        plan.SemanticAfterTree = live.SemanticTree;
        plan.SemanticAfterNormalizedTree = live.SemanticNormalizedTree;
        plan.VolumesAfter = live.Volumes;
        plan.FullGeometryAfter = live.FullGeometry;
        plan.GeometryAfter = live.Geometry;
        plan.ConstraintsAfter = live.Constraints;
        plan.FramesAfter = live.Frames;
        plan.ReferenceStatesAfter = live.ReferenceStates;
        plan.DimensionAssociationsAfter = live.DimensionAssociations;
        plan.SourceAssociationsAfter = live.SourceAssociations;
        plan.SourceAssociationsTreeAfter = live.SourceAssociationsTree;
        plan.BodySignaturesAfter = live.BodySignatures;
        plan.FeatureOrderTagsAfter = live.FeatureOrderTags;
        plan.FeatureStatesAfter = live.FeatureStates;
        plan.FeatureInventoryAfter = live.FeatureInventory;
        plan.FeatureInventoryAfterNormalized = live.FeatureInventoryNormalized;
        plan.HistoryAfter = live.History;
        plan.HistoryAfterNormalized = live.HistoryNormalized;
        plan.ExpressionsAfter = live.Expressions;
        plan.ExpressionsAfterNormalized = live.ExpressionsNormalized;
        plan.CurveInventoryAfter = live.CurveInventory;
        plan.HelperTagsAfter = live.HelperTags;
        plan.ContourCandidatesAfter = live.ContourCandidates;
        plan.ContourCandidatesAfterText = live.ContourCandidatesText;
    }

    private static Dictionary<string, object> EvaluateUg11SketchReferenceConversion(
        Ug11SketchReferenceConversionPlan plan, Ug11SketchReferenceConversionLiveState live,
        List<Ug11SketchReferenceConversionObjectState> objectsAfter,
        Dictionary<string, object> factoryEvidence, bool captureAfterBaseline)
    {
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        Dictionary<string, object> measured = new Dictionary<string, object>(StringComparer.Ordinal);
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);

        HashSet<string> selectedDimensionTags = Ug11RefConvSelectedDimensionTags(plan.Objects);
        HashSet<string> promotedDimensionTags = Ug11RefConvPromotionDimensionTags(plan.Objects);

        bool volumesPreserved = Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, live.Volumes);
        bool bodySignaturesPreserved = StringDictionariesEqual(plan.BodySignaturesBefore, live.BodySignatures);
        bool bodies = volumesPreserved && bodySignaturesPreserved;

        bool fullGeometryPreserved = Ug11RefConvValuesEqual(plan.FullGeometryBefore, live.FullGeometry,
            Ug11RefConvGeomAbsTolMm, Ug11RefConvGeomRelTol) &&
            (captureAfterBaseline || Ug11RefConvValuesEqual(plan.FullGeometryAfter, live.FullGeometry,
                Ug11RefConvGeomAbsTolMm, Ug11RefConvGeomRelTol));
        bool nativeGeometryPreserved = Ug11RefConvPureGeometryMapsEqual(plan.GeometryBefore, live.Geometry) &&
            (captureAfterBaseline || Ug11RefConvPureGeometryMapsEqual(plan.GeometryAfter, live.Geometry));
        bool geometry = fullGeometryPreserved && nativeGeometryPreserved;

        bool allNonTargetConstraintsPreserved = Ug11RefConvConstraintMapsEqual(
            plan.ConstraintsBefore, live.Constraints, selectedDimensionTags, promotedDimensionTags);
        Dictionary<string, object> dimensionEvidence;
        bool selectedDimensions = Ug11RefConvSelectedDimensionsMatch(plan.Objects, objectsAfter,
            plan.TargetState, out dimensionEvidence);
        bool constraints = allNonTargetConstraintsPreserved && selectedDimensions;

        bool frames = Ug11OffsetStringMapsEqual(plan.FramesBefore, live.Frames);

        Dictionary<string, object> referenceEvidence;
        bool references = Ug11RefConvReferenceStatesMatch(plan, live.ReferenceStates, out referenceEvidence);

        Dictionary<string, object> targetEvidence;
        bool objectStates = Ug11RefConvObjectsHaveExpectedState(plan.Objects, objectsAfter,
            plan.TargetState, out targetEvidence);
        bool nativeInputs = factoryEvidence != null && Ug11RefConvFactoryInputsMatch(plan, factoryEvidence);
        bool targets = objectStates && selectedDimensions && nativeInputs;

        bool dimensionAssociations = String.Equals(plan.DimensionAssociationsBefore, live.DimensionAssociations, StringComparison.Ordinal);
        bool cprojSourceAssociations = Ug11RefConvValuesEqual(plan.SourceAssociationsTreeBefore,
            live.SourceAssociationsTree, Ug11RefConvGeomAbsTolMm, Ug11RefConvGeomRelTol) &&
            (captureAfterBaseline || Ug11RefConvValuesEqual(plan.SourceAssociationsTreeAfter,
                live.SourceAssociationsTree, Ug11RefConvGeomAbsTolMm, Ug11RefConvGeomRelTol));
        bool sourceAssociations = cprojSourceAssociations && dimensionAssociations;

        Dictionary<string, object> expressionMembershipEvidence;
        bool expressionMembership = Ug11RefConvFeatureExpressionMembershipMatches(
            plan.FeatureTag, plan.FeatureId, plan.FeatureStatesBefore, live.FeatureStates,
            plan.SemanticSnapshotBefore, live.Capture, plan.Objects, out expressionMembershipEvidence);

        bool semanticDeltaLimited = Ug11RefConvValuesEqual(plan.SemanticBeforeNormalizedTree,
            live.SemanticNormalizedTree, Ug11RefConvGeomAbsTolMm, Ug11RefConvGeomRelTol);
        bool historyPreserved = String.Equals(plan.HistoryBeforeNormalized, live.HistoryNormalized, StringComparison.Ordinal);
        bool featureInventoryPreserved = String.Equals(plan.FeatureInventoryBeforeNormalized, live.FeatureInventoryNormalized, StringComparison.Ordinal);
        bool featureOrderPreserved = Ug11RefConvStringListsEqual(plan.FeatureOrderTagsBefore, live.FeatureOrderTags);
        bool expressionsPreserved = String.Equals(plan.ExpressionsBeforeNormalized, live.ExpressionsNormalized, StringComparison.Ordinal) &&
            (captureAfterBaseline || String.Equals(plan.ExpressionsAfterNormalized, live.ExpressionsNormalized, StringComparison.Ordinal));
        bool afterSnapshotStable = captureAfterBaseline || (
            Ug11RefConvValuesEqual(plan.SemanticAfterTree, live.SemanticTree,
                Ug11RefConvGeomAbsTolMm, Ug11RefConvGeomRelTol) &&
            String.Equals(plan.HistoryAfter, live.History, StringComparison.Ordinal) &&
            String.Equals(plan.FeatureInventoryAfter, live.FeatureInventory, StringComparison.Ordinal) &&
            String.Equals(plan.ExpressionsAfter, live.Expressions, StringComparison.Ordinal));
        bool history = semanticDeltaLimited && historyPreserved && featureInventoryPreserved &&
            featureOrderPreserved && expressionsPreserved && expressionMembership && afterSnapshotStable;

        bool curveInventoryPreserved = Ug11RefConvCurveInventoriesEqual(plan.CurveInventoryBefore, live.CurveInventory) &&
            (captureAfterBaseline || Ug11RefConvCurveInventoriesEqual(plan.CurveInventoryAfter, live.CurveInventory));
        bool helperInventoryPreserved = PatternHelperTagInventoriesEqual(plan.HelperTagsBefore, live.HelperTags);
        bool nonTargets = references && curveInventoryPreserved && helperInventoryPreserved;

        bool solver = false;
        Dictionary<string, object> solverEvidence;
        if (plan.SolverBefore != null && plan.SolverCalculatedAfter != null)
            solver = Ug11RefConvSolverDidNotWorsen(plan.SolverBefore, plan.SolverCalculatedAfter, live.Solver, out solverEvidence);
        else
        {
            solverEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "solver_assessment", "UNAVAILABLE" },
                { "solver_status_worsened", true },
                { "calculate_status_called", false },
                { "work_region_scope_before_conversion", "UG11_API_UNAVAILABLE" },
                { "work_region_scope_after_conversion", "UG11_API_UNAVAILABLE" }
            };
        }

        if (captureAfterBaseline) Ug11RefConvCaptureAfter(plan, live);

        bool profileCandidates = live.ContourCandidates != null && live.ContourCandidatesText != null &&
            String.Equals(live.ContourCandidatesText, M2Json.CanonicalText(live.ContourCandidates), StringComparison.Ordinal) &&
            (captureAfterBaseline || String.Equals(plan.ContourCandidatesAfterText, live.ContourCandidatesText, StringComparison.Ordinal));

        bool dirty;
        if (captureAfterBaseline)
        {
            plan.DirtyAfter = live.Dirty;
            plan.DirtyAfterCaptured = true;
            dirty = true;
        }
        else dirty = plan.DirtyAfter == live.Dirty;

        measured["reference_conversion_targets"] = targetEvidence;
        targetEvidence["native_inputs_match_factory"] = nativeInputs;
        targetEvidence["factory_evidence"] = factoryEvidence;
        measured["sketch_geometry"] = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "full_geometry_preserved", fullGeometryPreserved },
            { "native_sketch_geometry_preserved", nativeGeometryPreserved },
            { "geometry_count_before", plan.GeometryBefore.Count },
            { "geometry_count_after", live.Geometry.Count },
            { "geometry_ulp_tolerance_mm", Ug11RefConvGeomAbsTolMm },
            { "geometry_ulp_relative_tolerance", Ug11RefConvGeomRelTol }
        };
        measured["sketch_constraints"] = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "all_non_target_constraints_preserved", allNonTargetConstraintsPreserved },
            { "selected_dimension_state_matches", selectedDimensions },
            { "dimension_details", dimensionEvidence },
            { "constraint_count_before", CountUg11OffsetConstraints(plan.ConstraintsBefore) },
            { "constraint_count_after", CountUg11OffsetConstraints(live.Constraints) }
        };
        measured["sketch_frames"] = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "preserved", frames }
        };
        measured["source_associations"] = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "dimension_associations_preserved", dimensionAssociations },
            { "committed_projection_source_associations_preserved", cprojSourceAssociations },
            { "before", plan.SourceAssociationsBefore },
            { "after", live.SourceAssociations }
        };
        measured["non_target_geometry"] = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "unselected_reference_states_preserved", references },
            { "complete_part_curve_inventory_preserved", curveInventoryPreserved },
            { "part_helper_inventory_preserved", helperInventoryPreserved },
            { "reference_status_details", referenceEvidence }
        };
        measured["history"] = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "semantic_delta_limited_to_requested_states", semanticDeltaLimited },
            { "feature_history_preserved_except_selected_expression_membership", historyPreserved },
            { "feature_inventory_preserved_except_selected_expression_membership", featureInventoryPreserved },
            { "feature_order_preserved", featureOrderPreserved },
            { "selected_expression_membership", expressionMembershipEvidence },
            { "after_snapshot_matches_execute", afterSnapshotStable },
            { "raw_feature_history_before", plan.HistoryBefore },
            { "raw_feature_history_after", live.History },
            { "raw_feature_inventory_before", plan.FeatureInventoryBefore },
            { "raw_feature_inventory_after", live.FeatureInventory },
            { "expression_state_preserved", expressionsPreserved },
            { "expression_inventory_raw_before", plan.ExpressionsBefore },
            { "expression_inventory_raw_after", live.Expressions }
        };
        measured["bodies"] = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "volumes_preserved", volumesPreserved },
            { "body_signatures_preserved", bodySignaturesPreserved },
            { "body_count_before", plan.BodySignaturesBefore.Count },
            { "body_count_after", live.BodySignatures.Count },
            { "preserved", bodies }
        };
        measured["sketch_solver_status"] = solverEvidence;
        measured["profile_candidates"] = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "basis", "UF_reference_status_Active_only" },
            { "actual_section_validation_performed", false },
            { "section_constructed", false },
            { "candidates_before", plan.ContourCandidatesBefore },
            { "candidates_after", live.ContourCandidates },
            { "candidate_count_before", plan.ContourCandidatesBefore == null ? 0 : plan.ContourCandidatesBefore.Count },
            { "candidate_count_after", live.ContourCandidates == null ? 0 : live.ContourCandidates.Count }
        };
        measured["dirty_state"] = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "dirty_before", plan.DirtyBefore },
            { "dirty_after", live.Dirty },
            { "matches_execute", dirty }
        };

        checks["reference_conversion_targets"] = Ug11CornerCheck(targets ? "VERIFIED" : "MISMATCH",
            measured["reference_conversion_targets"] as Dictionary<string, object>);
        checks["sketch_geometry"] = Ug11CornerCheck(geometry ? "VERIFIED" : "MISMATCH",
            measured["sketch_geometry"] as Dictionary<string, object>);
        checks["sketch_constraints"] = Ug11CornerCheck(constraints ? "VERIFIED" : "MISMATCH",
            measured["sketch_constraints"] as Dictionary<string, object>);
        checks["sketch_frames"] = Ug11CornerCheck(frames ? "VERIFIED" : "MISMATCH",
            measured["sketch_frames"] as Dictionary<string, object>);
        checks["source_associations"] = Ug11CornerCheck(sourceAssociations ? "VERIFIED" : "MISMATCH",
            measured["source_associations"] as Dictionary<string, object>);
        checks["non_target_geometry"] = Ug11CornerCheck(nonTargets ? "VERIFIED" : "MISMATCH",
            measured["non_target_geometry"] as Dictionary<string, object>);
        checks["history"] = Ug11CornerCheck(history ? "VERIFIED" : "MISMATCH",
            measured["history"] as Dictionary<string, object>);
        checks["bodies"] = Ug11CornerCheck(bodies ? "VERIFIED" : "MISMATCH",
            measured["bodies"] as Dictionary<string, object>);
        checks["sketch_solver_status"] = Ug11CornerCheck(solver ? "VERIFIED" : "MISMATCH",
            measured["sketch_solver_status"] as Dictionary<string, object>);
        checks["profile_candidates"] = Ug11CornerCheck(profileCandidates ? "VERIFIED" : "MISMATCH",
            measured["profile_candidates"] as Dictionary<string, object>);
        checks["dirty_state"] = Ug11CornerCheck(dirty ? "VERIFIED" : "MISMATCH",
            measured["dirty_state"] as Dictionary<string, object>);

        result["checks"] = checks;
        result["measured"] = measured;
        return result;
    }

    private static bool Ug11RefConvChecksPassed(Dictionary<string, object> evidence)
    {
        Dictionary<string, object> checks = evidence == null ? null : evidence["checks"] as Dictionary<string, object>;
        if (checks == null) return false;
        foreach (string name in Ug11RefConvCheckNames)
        {
            object value;
            Dictionary<string, object> check = checks.TryGetValue(name, out value) ? value as Dictionary<string, object> : null;
            if (check == null || !String.Equals(Convert.ToString(check["status"], CultureInfo.InvariantCulture),
                "VERIFIED", StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool Ug11RefConvFactoryInputsMatch(Ug11SketchReferenceConversionPlan plan,
        Dictionary<string, object> factoryEvidence)
    {
        if (plan == null || factoryEvidence == null || plan.ChangedNativeInputTags == null) return false;
        object selectAllValue, countValue, stateValue, outputStateValue, inputTagsValue, builderTagsValue;
        bool selectAllRead = factoryEvidence.TryGetValue("select_all_project_feature_curves", out selectAllValue) &&
            selectAllValue is bool;
        bool selectAll = selectAllRead && (bool)selectAllValue;
        int count = -1;
        if (factoryEvidence.TryGetValue("input_count", out countValue))
            try { count = Convert.ToInt32(countValue, CultureInfo.InvariantCulture); } catch { }
        string target = factoryEvidence.TryGetValue("target_state", out stateValue)
            ? Convert.ToString(stateValue, CultureInfo.InvariantCulture) : null;
        string outputState = factoryEvidence.TryGetValue("output_state_readback", out outputStateValue)
            ? Convert.ToString(outputStateValue, CultureInfo.InvariantCulture) : null;
        string expectedOutputState = String.Equals(plan.TargetState, "reference", StringComparison.Ordinal)
            ? "Reference" : "Active";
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

    private static bool Ug11RefConvConstraintMapsEqual(
        Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> expected,
        Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> actual,
        HashSet<string> allowedDimensionStateChanges,
        HashSet<string> allowedDimensionExpressionChanges)
    {
        if (expected == null || actual == null || expected.Count != actual.Count) return false;
        foreach (KeyValuePair<string, Dictionary<string, Ug11CornerConstraintRecord>> sketch in expected)
        {
            Dictionary<string, Ug11CornerConstraintRecord> current;
            if (!actual.TryGetValue(sketch.Key, out current) || sketch.Value == null || current == null ||
                sketch.Value.Count != current.Count) return false;
            foreach (KeyValuePair<string, Ug11CornerConstraintRecord> constraint in sketch.Value)
            {
                Ug11CornerConstraintRecord readback;
                if (!current.TryGetValue(constraint.Key, out readback) || readback == null || constraint.Value == null)
                    return false;
                if (allowedDimensionStateChanges != null && allowedDimensionStateChanges.Contains(constraint.Key))
                {
                    Dictionary<string, object> before = Ug11RefConvDeepClone(constraint.Value.Record) as Dictionary<string, object>;
                    Dictionary<string, object> after = Ug11RefConvDeepClone(readback.Record) as Dictionary<string, object>;
                    if (before == null || after == null) return false;
                    before.Remove("dimension_state");
                    before.Remove("is_driving");
                    after.Remove("dimension_state");
                    after.Remove("is_driving");
                    if (allowedDimensionExpressionChanges != null && allowedDimensionExpressionChanges.Contains(constraint.Key))
                    {
                        before.Remove("expression_rhs");
                        before.Remove("expression_value");
                        after.Remove("expression_rhs");
                        after.Remove("expression_value");
                    }
                    if (!String.Equals(M2Json.CanonicalText(before), M2Json.CanonicalText(after), StringComparison.Ordinal))
                        return false;
                }
                else if (!String.Equals(constraint.Value.Signature, readback.Signature, StringComparison.Ordinal))
                    return false;
            }
        }
        return true;
    }

    private static bool Ug11RefConvReferenceStatesMatch(Ug11SketchReferenceConversionPlan plan,
        Dictionary<string, int> after, out Dictionary<string, object> evidence)
    {
        List<object> changed = new List<object>();
        List<object> missing = new List<object>();
        int preserved = 0;
        if (plan.ReferenceStatesBefore != null)
        {
            foreach (KeyValuePair<string, int> pair in plan.ReferenceStatesBefore)
            {
                int actual;
                if (after == null || !after.TryGetValue(pair.Key, out actual))
                {
                    missing.Add(pair.Key);
                    continue;
                }
                Ug11SketchReferenceConversionObjectState targetCurve = null;
                foreach (Ug11SketchReferenceConversionObjectState item in plan.Objects)
                    if (item.Kind == "curve" && String.Equals(item.Tag, pair.Key, StringComparison.Ordinal))
                        targetCurve = item;
                int expected = pair.Value;
                if (targetCurve != null)
                    expected = targetCurve.ExpectedAfter == "reference"
                        ? Convert.ToInt32(UFSket.ReferenceStatus.Reference, CultureInfo.InvariantCulture)
                        : Convert.ToInt32(UFSket.ReferenceStatus.Active, CultureInfo.InvariantCulture);
                if (actual != expected)
                    changed.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "tag", pair.Key }, { "before", pair.Value }, { "expected", expected },
                        { "after", actual }, { "selected", targetCurve != null }
                    });
                else preserved++;
            }
        }
        List<object> added = new List<object>();
        if (after != null)
            foreach (string tag in after.Keys)
                if (plan.ReferenceStatesBefore == null || !plan.ReferenceStatesBefore.ContainsKey(tag)) added.Add(tag);

        evidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "baseline_curve_count", plan.ReferenceStatesBefore == null ? 0 : plan.ReferenceStatesBefore.Count },
            { "current_curve_count", after == null ? 0 : after.Count },
            { "preserved_or_expected_count", preserved },
            { "unexpected_status_changes", changed },
            { "missing_tags", missing },
            { "unexpected_new_tags", added }
        };
        return after != null && plan.ReferenceStatesBefore != null &&
            after.Count == plan.ReferenceStatesBefore.Count &&
            changed.Count == 0 && missing.Count == 0 && added.Count == 0;
    }

    // Trap E: Dimension ComputedSize & expression normalization within max(1e-7, max(|a|,|b|)*1e-9).
    private static bool Ug11RefConvSelectedDimensionsMatch(
        List<Ug11SketchReferenceConversionObjectState> before,
        List<Ug11SketchReferenceConversionObjectState> after, string targetState,
        out Dictionary<string, object> evidence)
    {
        List<object> details = new List<object>();
        bool allMatch = before != null && after != null && before.Count == after.Count;
        if (before != null && after != null && before.Count == after.Count)
        {
            for (int i = 0; i < before.Count; i++)
            {
                Ug11SketchReferenceConversionObjectState first = before[i];
                Ug11SketchReferenceConversionObjectState current = after[i];
                if (first.Kind != "dimension") continue;
                bool stateMatch = String.Equals(current.StateBefore, targetState, StringComparison.Ordinal);
                bool associationMatch = String.Equals(first.Tag, current.Tag, StringComparison.Ordinal) &&
                    String.Equals(first.AssociatedDimensionTag, current.AssociatedDimensionTag, StringComparison.Ordinal) &&
                    String.Equals(first.AssociatedDimensionId, current.AssociatedDimensionId, StringComparison.Ordinal) &&
                    String.Equals(first.ExpressionTag, current.ExpressionTag, StringComparison.Ordinal) &&
                    String.Equals(first.ExpressionId, current.ExpressionId, StringComparison.Ordinal) &&
                    String.Equals(first.ExpressionName, current.ExpressionName, StringComparison.Ordinal) &&
                    String.Equals(first.ExpressionUnit, current.ExpressionUnit, StringComparison.Ordinal) &&
                    String.Equals(first.ConstraintType, current.ConstraintType, StringComparison.Ordinal);
                bool computedSizeMatch = first.ComputedSizeBefore.HasValue && current.ComputedSizeBefore.HasValue &&
                    Ug11RefConvNearlyEqual(first.ComputedSizeBefore.Value, current.ComputedSizeBefore.Value);
                bool promotion = Ug11RefConvIsReferenceToActivePromotion(first);
                bool expressionValueMatch = false;
                bool expressionRhsMatch = false;
                double afterRhsValue;
                if (promotion && first.ComputedSizeBefore.HasValue)
                {
                    expressionValueMatch = current.ExpressionValueBefore.HasValue &&
                        Ug11RefConvNearlyEqual(current.ExpressionValueBefore.Value, first.ComputedSizeBefore.Value);
                    expressionRhsMatch = Ug11RefConvTryParseNumericRhs(
                        current.ExpressionRightHandSideBefore, out afterRhsValue) &&
                        Ug11RefConvNearlyEqual(afterRhsValue, first.ComputedSizeBefore.Value);
                }
                else
                {
                    expressionValueMatch = first.ExpressionValueBefore.HasValue && current.ExpressionValueBefore.HasValue &&
                        Ug11RefConvNearlyEqual(first.ExpressionValueBefore.Value, current.ExpressionValueBefore.Value);
                    expressionRhsMatch = String.Equals(first.ExpressionRightHandSideBefore,
                        current.ExpressionRightHandSideBefore, StringComparison.Ordinal);
                }
                if (!stateMatch || !associationMatch || !computedSizeMatch ||
                    !expressionValueMatch || !expressionRhsMatch) allMatch = false;
                details.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "object_id", first.Id }, { "constraint_tag", first.Tag },
                    { "associated_dimension_tag_before", first.AssociatedDimensionTag },
                    { "associated_dimension_tag_after", current.AssociatedDimensionTag },
                    { "state_after", current.StateBefore }, { "expected_state", targetState },
                    { "state_matches", stateMatch },
                    { "computed_size_before", first.ComputedSizeBefore },
                    { "computed_size_after", current.ComputedSizeBefore },
                    { "computed_size_matches", computedSizeMatch },
                    { "expression_name_matches", String.Equals(first.ExpressionName, current.ExpressionName, StringComparison.Ordinal) },
                    { "expression_units_match", String.Equals(first.ExpressionUnit, current.ExpressionUnit, StringComparison.Ordinal) },
                    { "expression_value_before", first.ExpressionValueBefore },
                    { "expression_value_after", current.ExpressionValueBefore },
                    { "expression_value_matches_policy", expressionValueMatch },
                    { "expression_right_hand_side_before", first.ExpressionRightHandSideBefore },
                    { "expression_right_hand_side_after", current.ExpressionRightHandSideBefore },
                    { "expression_right_hand_side_matches_policy", expressionRhsMatch },
                    { "reference_to_active_uses_preconversion_computed_size", promotion }
                });
            }
        }
        evidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "selected_dimensions", details },
            { "selected_dimension_states_match", allMatch }
        };
        return allMatch;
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
        {
            Ug11SketchReferenceConversionObjectState left = expected[i];
            Ug11SketchReferenceConversionObjectState right = actual[i];
            if (!String.Equals(left.Id, right.Id, StringComparison.Ordinal) ||
                !String.Equals(left.Kind, right.Kind, StringComparison.Ordinal) ||
                !String.Equals(left.Tag, right.Tag, StringComparison.Ordinal) ||
                !String.Equals(left.NativeInputTag, right.NativeInputTag, StringComparison.Ordinal) ||
                !String.Equals(left.StateBefore, right.StateBefore, StringComparison.Ordinal))
                return false;
            if (left.Kind == "dimension")
            {
                if (!String.Equals(left.ExpressionRightHandSideBefore, right.ExpressionRightHandSideBefore, StringComparison.Ordinal) ||
                    !left.ExpressionValueBefore.HasValue || !right.ExpressionValueBefore.HasValue ||
                    !Ug11RefConvNearlyEqual(left.ExpressionValueBefore.Value, right.ExpressionValueBefore.Value) ||
                    !left.ComputedSizeBefore.HasValue || !right.ComputedSizeBefore.HasValue ||
                    !Ug11RefConvNearlyEqual(left.ComputedSizeBefore.Value, right.ComputedSizeBefore.Value))
                    return false;
            }
        }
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
                !String.Equals(left.ConstraintType, right.ConstraintType, StringComparison.Ordinal) ||
                !String.Equals(left.NativeInputTag, right.NativeInputTag, StringComparison.Ordinal) ||
                !String.Equals(left.AssociatedDimensionTag, right.AssociatedDimensionTag, StringComparison.Ordinal) ||
                !String.Equals(left.AssociatedDimensionId, right.AssociatedDimensionId, StringComparison.Ordinal) ||
                !String.Equals(left.ExpressionTag, right.ExpressionTag, StringComparison.Ordinal) ||
                !String.Equals(left.ExpressionId, right.ExpressionId, StringComparison.Ordinal) ||
                !String.Equals(left.ExpressionName, right.ExpressionName, StringComparison.Ordinal) ||
                !String.Equals(left.ExpressionUnit, right.ExpressionUnit, StringComparison.Ordinal) ||
                !String.Equals(left.ExpectedAfter, right.ExpectedAfter, StringComparison.Ordinal))
                return false;
            if (compareState && (!String.Equals(left.StateBefore, right.StateBefore, StringComparison.Ordinal) ||
                left.WillChange != right.WillChange)) return false;
            if (left.Kind == "dimension")
            {
                if (!left.ComputedSizeBefore.HasValue || !right.ComputedSizeBefore.HasValue ||
                    !Ug11RefConvNearlyEqual(left.ComputedSizeBefore.Value, right.ComputedSizeBefore.Value))
                    return false;
                if (compareState && (!String.Equals(left.ExpressionRightHandSideBefore, right.ExpressionRightHandSideBefore, StringComparison.Ordinal) ||
                    !left.ExpressionValueBefore.HasValue || !right.ExpressionValueBefore.HasValue ||
                    !Ug11RefConvNearlyEqual(left.ExpressionValueBefore.Value, right.ExpressionValueBefore.Value)))
                    return false;
            }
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
            double computedSize = after[i].AssociatedDimension.ComputedSize;
            if (!Ug11P2ReadSupport.IsFinite(computedSize))
                throw new M2ModelException("MODEL_READ_FAILED",
                    "selected AssociatedDimension.ComputedSize is non-finite after update");
            before[i].ComputedSizeAfter = Ug11P2ReadSupport.CleanZero(computedSize);
            before[i].ExpressionRightHandSideAfter = after[i].ExpressionRightHandSideBefore;
            before[i].ExpressionValueAfter = after[i].ExpressionValueBefore;
        }
    }

    private static HashSet<string> Ug11RefConvSelectedDimensionTags(
        List<Ug11SketchReferenceConversionObjectState> objects)
    {
        HashSet<string> result = new HashSet<string>(StringComparer.Ordinal);
        if (objects != null)
            foreach (Ug11SketchReferenceConversionObjectState item in objects)
                if (item.Kind == "dimension") result.Add(item.Tag);
        return result;
    }

    private static HashSet<string> Ug11RefConvPromotionDimensionIds(
        List<Ug11SketchReferenceConversionObjectState> objects)
    {
        HashSet<string> result = new HashSet<string>(StringComparer.Ordinal);
        if (objects != null)
            foreach (Ug11SketchReferenceConversionObjectState item in objects)
                if (Ug11RefConvIsReferenceToActivePromotion(item)) result.Add(item.Id);
        return result;
    }

    private static HashSet<string> Ug11RefConvPromotionDimensionTags(
        List<Ug11SketchReferenceConversionObjectState> objects)
    {
        HashSet<string> result = new HashSet<string>(StringComparer.Ordinal);
        if (objects != null)
            foreach (Ug11SketchReferenceConversionObjectState item in objects)
                if (Ug11RefConvIsReferenceToActivePromotion(item)) result.Add(item.Tag);
        return result;
    }

    private static HashSet<string> Ug11RefConvPromotionExpressionIds(
        List<Ug11SketchReferenceConversionObjectState> objects)
    {
        HashSet<string> result = new HashSet<string>(StringComparer.Ordinal);
        if (objects != null)
            foreach (Ug11SketchReferenceConversionObjectState item in objects)
                if (Ug11RefConvIsReferenceToActivePromotion(item)) result.Add(item.ExpressionId);
        return result;
    }

    private static bool Ug11RefConvIsReferenceToActivePromotion(Ug11SketchReferenceConversionObjectState item)
    {
        return item != null && item.Kind == "dimension" && item.WillChange &&
            String.Equals(item.StateBefore, "reference", StringComparison.Ordinal) &&
            String.Equals(item.ExpectedAfter, "active", StringComparison.Ordinal);
    }

    private static int Ug11RefConvSolverSeverity(string status)
    {
        if (String.IsNullOrEmpty(status)) return 0;
        if (status.IndexOf("Failed", StringComparison.OrdinalIgnoreCase) >= 0 ||
            status.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0) return 3;
        if (status.IndexOf("Inconsistent", StringComparison.OrdinalIgnoreCase) >= 0) return 2;
        if (status.IndexOf("OverConstrained", StringComparison.OrdinalIgnoreCase) >= 0 ||
            status.IndexOf("Over Constrained", StringComparison.OrdinalIgnoreCase) >= 0) return 1;
        return 0;
    }

    private static bool Ug11RefConvSolverIsEvaluatedValid(string status, int degreesOfFreedom)
    {
        if (String.Equals(status, "UnderConstrained", StringComparison.Ordinal)) return degreesOfFreedom >= 0;
        if (String.Equals(status, "WellConstrained", StringComparison.Ordinal)) return degreesOfFreedom == 0;
        return false;
    }

    // Trap D: UG11 lacks CalculateStatus/WorkRegion/FindMovableObjects; still enforce strict evaluated-valid
    // and non-worsening checks across active pre-edit, post-Commit, and post-DoUpdate readbacks.
    private static bool Ug11RefConvSolverStatusWorsenedOrInvalid(Dictionary<string, object> before,
        Dictionary<string, object> calculatedAfter)
    {
        string beforeStatus = Ug11RefConvSolverStatus(before);
        string calculatedStatus = Ug11RefConvSolverStatus(calculatedAfter);
        int beforeSeverity = Ug11RefConvSolverSeverity(beforeStatus);
        int calculatedSeverity = Ug11RefConvSolverSeverity(calculatedStatus);
        int calculatedDof = Ug11RefConvSolverDofAsInt(calculatedAfter);
        bool calculatedValid = Ug11RefConvSolverIsEvaluatedValid(calculatedStatus, calculatedDof);
        return !calculatedValid || calculatedSeverity > beforeSeverity;
    }

    private static bool Ug11RefConvSolverDidNotWorsen(Dictionary<string, object> before,
        Dictionary<string, object> calculatedAfter, Dictionary<string, object> finalAfter,
        out Dictionary<string, object> evidence)
    {
        string beforeStatus = Ug11RefConvSolverStatus(before);
        string calculatedStatus = Ug11RefConvSolverStatus(calculatedAfter);
        string finalStatus = Ug11RefConvSolverStatus(finalAfter);
        int beforeSeverity = Ug11RefConvSolverSeverity(beforeStatus);
        int calculatedSeverity = Ug11RefConvSolverSeverity(calculatedStatus);
        int finalSeverity = Ug11RefConvSolverSeverity(finalStatus);
        int calculatedDof = Ug11RefConvSolverDofAsInt(calculatedAfter);
        int finalDof = Ug11RefConvSolverDofAsInt(finalAfter);
        bool calculatedValid = Ug11RefConvSolverIsEvaluatedValid(calculatedStatus, calculatedDof);
        bool finalValid = Ug11RefConvSolverIsEvaluatedValid(finalStatus, finalDof);
        bool notWorse = calculatedValid && finalValid && calculatedSeverity <= beforeSeverity &&
            finalSeverity <= beforeSeverity && finalSeverity <= calculatedSeverity;

        evidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "solver_before", before },
            { "solver_calculated_after", calculatedAfter },
            { "solver_after", finalAfter },
            { "solver_before_status", beforeStatus },
            { "solver_calculated_status_after", calculatedStatus },
            { "solver_status_after", finalStatus },
            { "solver_degrees_of_freedom_before", Ug11RefConvSolverDof(before) },
            { "solver_degrees_of_freedom_after", Ug11RefConvSolverDof(finalAfter) },
            { "solver_assessment", String.Equals(calculatedStatus, "NotEvaluated", StringComparison.Ordinal) ||
                String.Equals(finalStatus, "NotEvaluated", StringComparison.Ordinal)
                    ? "NOT_EVALUATED" : notWorse ? "NO_NEW_SOLVER_ERROR" : "NEW_OR_WORSENED_SOLVER_ERROR" },
            { "solver_error_severity_before", beforeSeverity },
            { "solver_error_severity_calculated_after", calculatedSeverity },
            { "solver_error_severity_after", finalSeverity },
            { "calculated_solver_status_valid", calculatedValid },
            { "final_solver_status_valid", finalValid },
            { "solver_status_worsened", !notWorse },
            { "degrees_of_freedom_is_informational", true },
            { "calculate_status_called", false },
            { "work_region_scope_before_conversion", "UG11_API_UNAVAILABLE" },
            { "work_region_scope_after_conversion", "UG11_API_UNAVAILABLE" }
        };
        return notWorse;
    }

    private static string Ug11RefConvSolverStatus(Dictionary<string, object> solver)
    {
        object value;
        return solver != null && solver.TryGetValue("status", out value)
            ? Convert.ToString(value, CultureInfo.InvariantCulture) : String.Empty;
    }

    private static object Ug11RefConvSolverDof(Dictionary<string, object> solver)
    {
        object value;
        return solver != null && solver.TryGetValue("degrees_of_freedom", out value) ? value : null;
    }

    private static int Ug11RefConvSolverDofAsInt(Dictionary<string, object> solver)
    {
        object value = Ug11RefConvSolverDof(solver);
        try { return Convert.ToInt32(value, CultureInfo.InvariantCulture); }
        catch { return Int32.MinValue; }
    }

    private static bool Ug11RefConvSolverSnapshotsEqual(Dictionary<string, object> expected,
        Dictionary<string, object> actual)
    {
        return expected != null && actual != null &&
            String.Equals(Ug11RefConvSolverStatus(expected), Ug11RefConvSolverStatus(actual), StringComparison.Ordinal) &&
            String.Equals(Convert.ToString(Ug11RefConvSolverDof(expected), CultureInfo.InvariantCulture),
                Convert.ToString(Ug11RefConvSolverDof(actual), CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private static Dictionary<string, object> BuildUg11SketchReferenceConversionResult(
        Ug11SketchReferenceConversionPlan plan, string revisionId, string state, bool verified,
        Dictionary<string, object> evidence, List<Ug11SketchReferenceConversionObjectState> objectsAfter)
    {
        return BuildUg11SketchReferenceConversionResult(plan, revisionId, state, verified,
            evidence, objectsAfter, false, null, null, null);
    }

    private static Dictionary<string, object> BuildUg11SketchReferenceConversionResult(
        Ug11SketchReferenceConversionPlan plan, string revisionId, string state, bool verified,
        Dictionary<string, object> evidence, List<Ug11SketchReferenceConversionObjectState> objectsAfter,
        bool useExplicitAfterState, bool? explicitDirtyAfter,
        Dictionary<string, object> explicitSolverAfter, List<object> explicitCandidatesAfter)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        List<object> objectsBefore = Ug11RefConvObjectRecords(plan, null, false);
        List<object> afterRecords = objectsAfter == null
            ? null : Ug11RefConvObjectRecords(plan, objectsAfter, true);
        result["kind"] = "edit_sketch_reference_conversion";
        result["revision_id"] = revisionId;
        result["sketch_id"] = plan == null ? null : plan.SketchId;
        result["sketch_tag"] = plan == null ? null : plan.SketchTag;
        result["target_feature_id"] = plan == null ? null : plan.FeatureId;
        result["target_state"] = plan == null ? null : plan.TargetState;
        result["state"] = state;
        result["mutation_state"] = state;
        result["verified"] = verified;
        result["objects"] = objectsBefore;
        result["objects_after"] = afterRecords;
        result["changed_count"] = plan == null || plan.Objects == null ? 0 : CountUg11RefConvChangedObjects(plan.Objects);
        result["dirty_before"] = plan == null ? null : (object)plan.DirtyBefore;
        result["dirty_after"] = useExplicitAfterState
            ? (explicitDirtyAfter.HasValue ? (object)explicitDirtyAfter.Value : null)
            : (plan == null || !plan.DirtyAfterCaptured ? null : (object)plan.DirtyAfter);
        result["solver_before"] = plan == null ? null : plan.SolverBefore;
        result["solver_after"] = useExplicitAfterState
            ? explicitSolverAfter : (plan == null ? null : plan.SolverAfter);
        result["solver_prepare"] = plan == null ? null : plan.SolverBeforePrepare;
        result["contour_candidates_before"] = plan == null ? new List<object>() : plan.ContourCandidatesBefore;
        result["contour_candidates_after"] = useExplicitAfterState
            ? explicitCandidatesAfter : (plan == null ? null : plan.ContourCandidatesAfter);
        result["contour_candidate_basis"] = "UF reference status Active only; not actual Section/profile validation";
        result["work_region_scope_before_conversion"] = "UG11_API_UNAVAILABLE";
        result["work_region_scope_after_conversion"] = "UG11_API_UNAVAILABLE";
        result["calculate_status_called"] = false;
        result["native_operation"] = plan == null ? null : plan.NativeOperationEvidence;
        result["evidence"] = evidence;
        return result;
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

    private static bool Ug11RefConvPureGeometryMapsEqual(
        Dictionary<string, Dictionary<string, object>> expected,
        Dictionary<string, Dictionary<string, object>> actual)
    {
        if (expected == null || actual == null || expected.Count != actual.Count) return false;
        foreach (KeyValuePair<string, Dictionary<string, object>> pair in expected)
        {
            Dictionary<string, object> cur;
            if (!actual.TryGetValue(pair.Key, out cur) ||
                !Ug11RefConvValuesEqual(pair.Value, cur, Ug11RefConvGeomAbsTolMm, Ug11RefConvGeomRelTol))
                return false;
        }
        return true;
    }

    private static bool Ug11RefConvCurveInventoriesEqual(
        Dictionary<string, Dictionary<string, object>> expected,
        Dictionary<string, Dictionary<string, object>> actual)
    {
        if (expected == null || actual == null || expected.Count != actual.Count) return false;
        foreach (KeyValuePair<string, Dictionary<string, object>> pair in expected)
        {
            Dictionary<string, object> cur;
            if (!actual.TryGetValue(pair.Key, out cur) ||
                !Ug11RefConvValuesEqual(pair.Value, cur, Ug11RefConvGeomAbsTolMm, Ug11RefConvGeomRelTol))
                return false;
        }
        return true;
    }

    private static bool Ug11RefConvValuesEqual(object left, object right, double absTol, double relTol)
    {
        return Ug11RefConvValuesEqualCore(left, right, absTol, relTol, false, false);
    }

    private static bool Ug11RefConvValuesEqualCore(object left, object right, double absTol, double relTol,
        bool inSplineNurbs, bool allowNumericText)
    {
        if (left == null || right == null) return left == null && right == null;
        if (Object.ReferenceEquals(left, right) && !Ug11RefConvIsFloating(left) &&
            !(allowNumericText && left is string)) return true;

        string leftStr = left as string;
        string rightStr = right as string;
        if (leftStr != null || rightStr != null)
        {
            if (leftStr == null || rightStr == null) return false;
            if (allowNumericText)
            {
                double a, b;
                if (!Double.TryParse(leftStr, NumberStyles.Float, CultureInfo.InvariantCulture, out a) ||
                    !Double.TryParse(rightStr, NumberStyles.Float, CultureInfo.InvariantCulture, out b) ||
                    !Ug11P2ReadSupport.IsFinite(a) || !Ug11P2ReadSupport.IsFinite(b))
                    return false;
                double limit = absTol + relTol * Math.Max(Math.Abs(a), Math.Abs(b));
                return Math.Abs(a - b) <= limit;
            }
            return String.Equals(leftStr, rightStr, StringComparison.Ordinal);
        }

        if (left is bool || right is bool)
            return left is bool && right is bool && (bool)left == (bool)right;

        if (Ug11RefConvIsIntegral(left) || Ug11RefConvIsIntegral(right))
        {
            if (!Ug11RefConvIsIntegral(left) || !Ug11RefConvIsIntegral(right)) return false;
            if (left is ulong || right is ulong)
            {
                if (left is ulong && right is ulong) return (ulong)left == (ulong)right;
                decimal da = Convert.ToDecimal(left, CultureInfo.InvariantCulture);
                decimal db = Convert.ToDecimal(right, CultureInfo.InvariantCulture);
                return da == db;
            }
            return Convert.ToInt64(left, CultureInfo.InvariantCulture) ==
                Convert.ToInt64(right, CultureInfo.InvariantCulture);
        }

        if (Ug11RefConvIsFloating(left) || Ug11RefConvIsFloating(right))
        {
            if (!Ug11RefConvIsFloating(left) || !Ug11RefConvIsFloating(right)) return false;
            double a = Convert.ToDouble(left, CultureInfo.InvariantCulture);
            double b = Convert.ToDouble(right, CultureInfo.InvariantCulture);
            if (!Ug11P2ReadSupport.IsFinite(a) || !Ug11P2ReadSupport.IsFinite(b)) return false;
            double limit = absTol + relTol * Math.Max(Math.Abs(a), Math.Abs(b));
            return Math.Abs(a - b) <= limit;
        }

        Dictionary<string, object> leftDict = left as Dictionary<string, object>;
        Dictionary<string, object> rightDict = right as Dictionary<string, object>;
        if (leftDict != null || rightDict != null)
        {
            if (leftDict == null || rightDict == null || leftDict.Count != rightDict.Count) return false;
            foreach (KeyValuePair<string, object> pair in leftDict)
            {
                object rightValue;
                if (!rightDict.TryGetValue(pair.Key, out rightValue)) return false;
                bool childInSplineNurbs = inSplineNurbs ||
                    String.Equals(pair.Key, "nurbs", StringComparison.Ordinal) ||
                    String.Equals(pair.Key, "nurbs_definition", StringComparison.Ordinal) ||
                    String.Equals(pair.Key, "native_interpolation_conditions", StringComparison.Ordinal);
                bool childAllowNumericText = allowNumericText ||
                    (childInSplineNurbs && (
                        String.Equals(pair.Key, "poles", StringComparison.Ordinal) ||
                        String.Equals(pair.Key, "knots", StringComparison.Ordinal) ||
                        String.Equals(pair.Key, "weights", StringComparison.Ordinal) ||
                        String.Equals(pair.Key, "slope", StringComparison.Ordinal) ||
                        String.Equals(pair.Key, "crvatr", StringComparison.Ordinal)));
                if (!Ug11RefConvValuesEqualCore(pair.Value, rightValue, absTol, relTol,
                    childInSplineNurbs, childAllowNumericText))
                    return false;
            }
            return true;
        }

        List<object> leftList = left as List<object>;
        List<object> rightList = right as List<object>;
        if (leftList != null || rightList != null)
        {
            if (leftList == null || rightList == null || leftList.Count != rightList.Count) return false;
            for (int i = 0; i < leftList.Count; i++)
                if (!Ug11RefConvValuesEqualCore(leftList[i], rightList[i], absTol, relTol,
                    inSplineNurbs, allowNumericText))
                    return false;
            return true;
        }

        Array leftArr = left as Array;
        Array rightArr = right as Array;
        if (leftArr != null || rightArr != null)
        {
            if (leftArr == null || rightArr == null || leftArr.Length != rightArr.Length) return false;
            for (int i = 0; i < leftArr.Length; i++)
                if (!Ug11RefConvValuesEqualCore(leftArr.GetValue(i), rightArr.GetValue(i), absTol, relTol,
                    inSplineNurbs, allowNumericText))
                    return false;
            return true;
        }

        return Object.Equals(left, right);
    }

    private static bool Ug11RefConvIsIntegral(object value)
    {
        return value is sbyte || value is byte || value is short || value is ushort ||
            value is int || value is uint || value is long || value is ulong;
    }

    private static bool Ug11RefConvIsFloating(object value)
    {
        return value is double || value is float || value is decimal;
    }

    private static bool Ug11RefConvNearlyEqual(double left, double right)
    {
        if (!Ug11P2ReadSupport.IsFinite(left) || !Ug11P2ReadSupport.IsFinite(right)) return false;
        double scale = Math.Max(Math.Abs(left), Math.Abs(right));
        double tolerance = Math.Max(1.0e-7, scale * 1.0e-9);
        return Math.Abs(left - right) <= tolerance;
    }

    private static bool Ug11RefConvStringListsEqual(List<string> left, List<string> right)
    {
        if (left == null || right == null || left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
            if (!String.Equals(left[i], right[i], StringComparison.Ordinal)) return false;
        return true;
    }

    private static List<object> Ug11RefConvSnapshotList(Dictionary<string, object> snapshot, string key)
    {
        object value;
        List<object> list = snapshot != null && snapshot.TryGetValue(key, out value) ? value as List<object> : null;
        if (list == null)
            throw new M2ModelException("MODEL_READ_FAILED", "F11 semantic snapshot missing list '" + key + "'");
        return list;
    }

    private static object Ug11RefConvDeepClone(object value)
    {
        if (value == null) return null;
        Dictionary<string, object> dict = value as Dictionary<string, object>;
        if (dict != null)
        {
            Dictionary<string, object> copy = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object> kv in dict)
                copy[kv.Key] = Ug11RefConvDeepClone(kv.Value);
            return copy;
        }
        List<object> list = value as List<object>;
        if (list != null)
        {
            List<object> copy = new List<object>(list.Count);
            for (int i = 0; i < list.Count; i++) copy.Add(Ug11RefConvDeepClone(list[i]));
            return copy;
        }
        object[] arr = value as object[];
        if (arr != null)
        {
            object[] copy = new object[arr.Length];
            for (int i = 0; i < arr.Length; i++) copy[i] = Ug11RefConvDeepClone(arr[i]);
            return copy;
        }
        return value;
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

    private static Dictionary<string, object> BuildUg11RefConvSketchFrame(Sketch sketch,
        out Point3d origin, out Vector3d axisX, out Vector3d axisY, out Vector3d normal)
    {
        if (sketch == null || sketch.Orientation == null)
            throw new M2ModelException("UNSUPPORTED_SKETCH_FRAME", "target Sketch orientation is unavailable");
        origin = sketch.Origin;
        Matrix3x3 m = sketch.Orientation.Element;
        Vector3d x = new Vector3d(m.Xx, m.Xy, m.Xz);
        Vector3d y = new Vector3d(m.Yx, m.Yy, m.Yz);
        Vector3d z = new Vector3d(m.Zx, m.Zy, m.Zz);
        double lx = Ug11RefConvVectorLength(x);
        double ly = Ug11RefConvVectorLength(y);
        double lz = Ug11RefConvVectorLength(z);
        if (!Ug11RefConvFinitePoint(origin) ||
            !Ug11RefConvFiniteVector(x) || !Ug11RefConvFiniteVector(y) || !Ug11RefConvFiniteVector(z) ||
            Math.Abs(lx - 1.0) > Ug11RefConvAngleTol ||
            Math.Abs(ly - 1.0) > Ug11RefConvAngleTol ||
            Math.Abs(lz - 1.0) > Ug11RefConvAngleTol ||
            Math.Abs(Ug11Dot(x, y)) > Ug11RefConvAngleTol ||
            Math.Abs(Ug11Dot(x, z)) > Ug11RefConvAngleTol ||
            Math.Abs(Ug11Dot(y, z)) > Ug11RefConvAngleTol ||
            Ug11Dot(Ug11P2ReadSupport.Cross(x, y), z) <= 0.0)
            throw new M2ModelException("UNSUPPORTED_SKETCH_FRAME", "Expected a right-handed orthonormal sketch frame");

        axisX = new Vector3d(x.X / lx, x.Y / lx, x.Z / lx);
        axisY = new Vector3d(y.X / ly, y.Y / ly, y.Z / ly);
        normal = new Vector3d(z.X / lz, z.Y / lz, z.Z / lz);

        Dictionary<string, object> frame = new Dictionary<string, object>(StringComparer.Ordinal);
        frame.Add("origin_mm", Ug11P2ReadSupport.PointList(origin));
        frame.Add("x_axis_world", Ug11P2ReadSupport.VectorList(axisX.X, axisX.Y, axisX.Z));
        frame.Add("y_axis_world", Ug11P2ReadSupport.VectorList(axisY.X, axisY.Y, axisY.Z));
        frame.Add("normal_world", Ug11P2ReadSupport.VectorList(normal.X, normal.Y, normal.Z));
        return frame;
    }

    private static List<Ug11SketchReferenceConversionObjectState> ResolveUg11SketchReferenceConversionObjects(
        Part part, Sketch sketch, UFSession uf, List<string> objectIds, string targetState,
        Dictionary<string, int> referenceStates)
    {
        if (part == null || sketch == null || uf == null || objectIds == null || referenceStates == null)
            throw new M2ModelException("MODEL_READ_FAILED",
                "F11 object resolution requires a Work Part, Sketch, UF session and state inventory");

        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null)
            throw new M2ModelException("MODEL_READ_FAILED",
                "Sketch.GetAllGeometry returned null during F11 resolution");

        Dictionary<string, List<Curve>> curvesById = new Dictionary<string, List<Curve>>(StringComparer.Ordinal);
        HashSet<Tag> seenCurveTags = new HashSet<Tag>();
        foreach (NXObject item in geometry)
        {
            if (item == null)
                throw new M2ModelException("UNSUPPORTED_MODEL",
                    "Sketch geometry contains null during F11 resolution");
            Curve curve = item as Curve;
            if (curve == null) continue;
            if (!seenCurveTags.Add(curve.Tag))
                throw new M2ModelException("MODEL_READ_FAILED",
                    "Sketch.GetAllGeometry returned a duplicate curve Tag during F11 resolution");
            if (curve.OwningPart == null || curve.OwningPart.Tag != part.Tag || curve.IsOccurrence)
                throw new M2ModelException("SKETCH_TARGET_MISMATCH",
                    "F11 curve is not owned by the requested Sketch in the Work Part");
            UFSket.ReferenceStatus ownershipStatus;
            try { uf.Sket.AskReferenceStatus(sketch.Tag, curve.Tag, out ownershipStatus); }
            catch (Exception ex)
            {
                throw new M2ModelException("SKETCH_TARGET_MISMATCH",
                    "F11 curve reference status could not be verified in the requested Sketch (" + ex.GetType().Name + ")");
            }
            string id = Ug11P2ReadSupport.RequiredJournalId(curve, "F11 Sketch curve");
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
            if (constraints == null)
                throw new M2ModelException("MODEL_READ_FAILED",
                    "Sketch constraint inventory returned null during F11 resolution");
            foreach (SketchConstraint constraint in constraints)
            {
                if (constraint == null)
                    throw new M2ModelException("UNSUPPORTED_MODEL",
                        "Sketch constraint inventory contains null during F11 resolution");
                SketchDimensionalConstraint dimension = constraint as SketchDimensionalConstraint;
                if (dimension == null) continue;
                if (!seenConstraintTags.Add(dimension.Tag)) continue;
                if (dimension.OwningPart == null || dimension.OwningPart.Tag != part.Tag || dimension.IsOccurrence)
                    throw new M2ModelException("SKETCH_TARGET_MISMATCH",
                        "F11 dimensional constraint is not owned by the bound Work Part");
                string id = Ug11P2ReadSupport.RequiredJournalId(dimension, "F11 dimensional constraint");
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
                if (!(curve is Line) && !(curve is Arc))
                    throw new M2ModelException("UNSUPPORTED_GEOMETRY",
                        "F11 explicit curve conversion currently supports native Line and Arc objects only");
                string tag = curve.Tag.ToString();
                UFSket.ReferenceStatus directStatus;
                try { uf.Sket.AskReferenceStatus(sketch.Tag, curve.Tag, out directStatus); }
                catch (Exception ex)
                {
                    throw new M2ModelException("MODEL_READ_FAILED",
                        "UF.Sket.AskReferenceStatus failed for selected curve (" + ex.GetType().Name + ")");
                }
                int directValue = Convert.ToInt32(directStatus, CultureInfo.InvariantCulture);
                int capturedStatus;
                if (!referenceStates.TryGetValue(tag, out capturedStatus) || capturedStatus != directValue)
                    throw new M2ModelException("MODEL_READ_FAILED",
                        "selected curve has no matching captured UF reference state");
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
                string constraintType = constraint.ConstraintType.ToString();
                if (!String.Equals(constraintType, "HorizontalDim", StringComparison.Ordinal) &&
                    !String.Equals(constraintType, "VerticalDim", StringComparison.Ordinal))
                    throw new M2ModelException("UNSUPPORTED_DIMENSION",
                        "F11 currently supports HorizontalDim and VerticalDim constraints only");
                Dimension associated = constraint.AssociatedDimension;
                if (associated == null || associated.OwningPart == null ||
                    associated.OwningPart.Tag != part.Tag || associated.IsOccurrence)
                    throw new M2ModelException("UNSUPPORTED_DIMENSION",
                        "selected dimensional constraint has no same-part AssociatedDimension");
                Sketch.DimensionGeometry[] dimensionGeometry = constraint.GetDimensionGeometry();
                if (dimensionGeometry == null || dimensionGeometry.Length == 0)
                    throw new M2ModelException("UNSUPPORTED_DIMENSION",
                        "selected dimensional constraint returned no dimension geometry");
                foreach (Sketch.DimensionGeometry operand in dimensionGeometry)
                {
                    if (operand.Geometry == null || operand.Geometry.OwningPart == null ||
                        operand.Geometry.OwningPart.Tag != part.Tag || operand.Geometry.IsOccurrence)
                        throw new M2ModelException("UNSUPPORTED_DIMENSION",
                            "selected dimensional constraint operand is not a same-part native Sketch object");
                }
                selected.StateBefore = Ug11RefConvDimensionState(constraint.DimensionState);

                Expression expression = constraint.AssociatedExpression;
                if (expression == null || expression.OwningPart == null || expression.OwningPart.Tag != part.Tag)
                    throw new M2ModelException("UNSUPPORTED_DIMENSION",
                        "F11 cannot convert the selected HorizontalDim/VerticalDim because its AssociatedExpression is missing or not owned by the Work Part");
                if (expression.Units == null || !String.Equals(expression.Units.Abbreviation, "mm", StringComparison.Ordinal))
                    throw new M2ModelException("UNSUPPORTED_DIMENSION",
                        "F11 supports only HorizontalDim/VerticalDim dimensions with a millimeter AssociatedExpression");

                double computedSize = associated.ComputedSize;
                if (!Ug11P2ReadSupport.IsFinite(computedSize))
                    throw new M2ModelException("MODEL_READ_FAILED",
                        "selected AssociatedDimension.ComputedSize is non-finite");
                double expressionValue = expression.Value;
                if (!Ug11P2ReadSupport.IsFinite(expressionValue))
                    throw new M2ModelException("MODEL_READ_FAILED",
                        "selected dimension expression Value is non-finite");
                computedSize = Ug11P2ReadSupport.CleanZero(computedSize);
                expressionValue = Ug11P2ReadSupport.CleanZero(expressionValue);

                selected.Constraint = constraint;
                selected.AssociatedDimension = associated;
                selected.AssociatedExpression = expression;
                selected.NativeObject = associated;
                selected.Kind = "dimension";
                selected.Tag = constraint.Tag.ToString();
                selected.ConstraintType = constraintType;
                selected.NativeInputTag = associated.Tag.ToString();
                selected.AssociatedDimensionTag = associated.Tag.ToString();
                selected.AssociatedDimensionId = Ug11P2ReadSupport.RequiredJournalId(associated, "F11 AssociatedDimension");
                selected.ExpressionTag = expression.Tag.ToString();
                selected.ExpressionId = Ug11P2ReadSupport.RequiredJournalId(expression, "F11 dimension expression");
                selected.ExpressionName = expression.Name;
                selected.ExpressionUnit = expression.Units.Abbreviation;
                selected.ExpressionRightHandSideBefore = expression.RightHandSide;
                selected.ExpressionRightHandSideAfter = expression.RightHandSide;
                selected.ExpressionValueBefore = expressionValue;
                selected.ExpressionValueAfter = expressionValue;
                selected.ComputedSizeBefore = computedSize;
                selected.WillChange = !String.Equals(selected.StateBefore, targetState, StringComparison.Ordinal);

                if (selected.WillChange)
                {
                    if (Ug11RefConvExpressionUseCount(part, selected.ExpressionTag) != 1)
                        throw new M2ModelException("UNSUPPORTED_DIMENSION_EXPRESSION",
                            "F11 cannot change a dimension whose expression is shared by another dimensional constraint");
                    Expression[] referencingExpressions = expression.GetReferencingExpressions();
                    if (referencingExpressions == null)
                        throw new M2ModelException("UNSUPPORTED_DIMENSION_EXPRESSION",
                            "UG11 returned null referencing-expression inventory for selected dimension");
                    if (referencingExpressions.Length > 0)
                        throw new M2ModelException("UNSUPPORTED_DIMENSION_EXPRESSION",
                            "F11 cannot change a dimension whose expression is referenced by another expression");
                    Feature[] usingFeatures = expression.GetUsingFeatures();
                    if (usingFeatures == null)
                        throw new M2ModelException("UNSUPPORTED_DIMENSION_EXPRESSION",
                            "UG11 returned null using-feature inventory for selected dimension");
                    foreach (Feature usingFeature in usingFeatures)
                    {
                        if (usingFeature == null)
                            throw new M2ModelException("UNSUPPORTED_DIMENSION_EXPRESSION",
                                "UG11 using-feature inventory contains a null entry for selected dimension");
                        if (!usingFeature.Tag.Equals(sketch.Feature.Tag))
                            throw new M2ModelException("UNSUPPORTED_DIMENSION_EXPRESSION",
                                "F11 cannot change a dimension whose expression is used by another feature");
                    }
                    double numericRhs;
                    if (!Ug11RefConvTryParseNumericRhs(selected.ExpressionRightHandSideBefore, out numericRhs))
                        throw new M2ModelException("UNSUPPORTED_DIMENSION_EXPRESSION",
                            "F11 dimension conversion requires a finite numeric literal dimension expression");
                }
            }

            if (String.IsNullOrEmpty(selected.Tag) || !selectedTags.Add(selected.Tag) ||
                String.IsNullOrEmpty(selected.NativeInputTag) || !selectedNativeTags.Add(selected.NativeInputTag))
                throw new M2ModelException("INVALID_REQUEST",
                    "object_ids resolve to duplicate native Sketch or builder input Tags");
            if (selected.Kind == "curve")
                selected.WillChange = !String.Equals(selected.StateBefore, targetState, StringComparison.Ordinal);
            result.Add(selected);
        }
        return result;
    }

    private static int Ug11RefConvExpressionUseCount(Part part, string expressionTag)
    {
        if (part == null || String.IsNullOrEmpty(expressionTag))
            throw new M2ModelException("MODEL_READ_FAILED",
                "F11 expression use count requires a Part and expression Tag");
        Sketch[] sketches = part.Sketches.ToArray();
        if (sketches == null)
            throw new M2ModelException("MODEL_READ_FAILED",
                "Sketch inventory returned null while checking shared F11 expressions");
        HashSet<Tag> referencingConstraintTags = new HashSet<Tag>();
        foreach (Sketch sk in sketches)
        {
            if (sk == null)
                throw new M2ModelException("UNSUPPORTED_MODEL",
                    "Sketch inventory contains null while checking shared F11 expressions");
            HashSet<Tag> seenInSketch = new HashSet<Tag>();
            foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
            {
                if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
                SketchConstraint[] constraints = sk.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type);
                if (constraints == null)
                    throw new M2ModelException("MODEL_READ_FAILED",
                        "Sketch constraints returned null while checking shared F11 expressions");
                foreach (SketchConstraint constraint in constraints)
                {
                    if (constraint == null)
                        throw new M2ModelException("UNSUPPORTED_MODEL",
                            "Sketch constraints contain null while checking shared F11 expressions");
                    SketchDimensionalConstraint dimension = constraint as SketchDimensionalConstraint;
                    if (dimension == null || !seenInSketch.Add(dimension.Tag)) continue;
                    Expression expression = dimension.AssociatedExpression;
                    if (expression != null &&
                        String.Equals(expression.Tag.ToString(), expressionTag, StringComparison.Ordinal))
                        referencingConstraintTags.Add(dimension.Tag);
                }
            }
        }
        return referencingConstraintTags.Count;
    }

    private static bool Ug11RefConvTryParseNumericRhs(string rightHandSide, out double value)
    {
        value = Double.NaN;
        if (String.IsNullOrWhiteSpace(rightHandSide) ||
            !Double.TryParse(rightHandSide.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
            !Ug11P2ReadSupport.IsFinite(value))
            return false;
        return true;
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
        throw new M2ModelException("UNSUPPORTED_OBJECT_STATE",
            "selected Sketch dimension has an unsupported DimensionState");
    }

    private static void CaptureUg11RefConvContourCandidates(Sketch sketch, UFSession uf,
        Dictionary<string, int> referenceStates, out List<object> candidates, out string candidatesText)
    {
        if (sketch == null || uf == null || referenceStates == null)
            throw new M2ModelException("MODEL_READ_FAILED",
                "F11 profile candidate capture requires a Sketch, UF session and UF reference state map");
        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null)
            throw new M2ModelException("MODEL_READ_FAILED",
                "Sketch.GetAllGeometry returned null during F11 candidate capture");

        List<Dictionary<string, object>> all = new List<Dictionary<string, object>>();
        HashSet<string> seenTags = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (NXObject item in geometry)
        {
            if (item == null)
                throw new M2ModelException("UNSUPPORTED_MODEL",
                    "Sketch geometry contains null during F11 candidate capture");
            Curve curve = item as Curve;
            if (curve == null) continue;
            string tag = curve.Tag.ToString();
            string id = Ug11P2ReadSupport.RequiredJournalId(curve, "F11 profile candidate curve");
            if (String.IsNullOrEmpty(tag) || !seenTags.Add(tag) || !seenIds.Add(id))
                throw new M2ModelException("MODEL_READ_FAILED",
                    "Sketch curve inventory has duplicate Tags or JournalIdentifiers during F11 candidate capture");
            UFSket.ReferenceStatus status;
            try { uf.Sket.AskReferenceStatus(sketch.Tag, curve.Tag, out status); }
            catch (Exception ex)
            {
                throw new M2ModelException("MODEL_READ_FAILED",
                    "UF.Sket.AskReferenceStatus failed during F11 candidate capture (" + ex.GetType().Name + ")");
            }
            int value = Convert.ToInt32(status, CultureInfo.InvariantCulture);
            int captured;
            if (!referenceStates.TryGetValue(tag, out captured) || captured != value)
                throw new M2ModelException("MODEL_READ_FAILED",
                    "F11 candidate status differs from the complete UF reference-state snapshot");
            string currentState = Ug11RefConvCurveState(status);
            all.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "curve_id", id },
                { "tag", tag },
                { "reference_status", currentState },
                { "reference_status_value", value },
                { "candidate", status == UFSket.ReferenceStatus.Active },
                { "assessment", "UF_STATUS_ONLY_NOT_SECTION_VALIDATION" }
            });
        }
        all.Sort(delegate(Dictionary<string, object> left, Dictionary<string, object> right)
        {
            return String.CompareOrdinal(Convert.ToString(left["tag"], CultureInfo.InvariantCulture),
                Convert.ToString(right["tag"], CultureInfo.InvariantCulture));
        });
        candidates = new List<object>();
        foreach (Dictionary<string, object> item in all)
            if (Boolean.Equals(item["candidate"], true)) candidates.Add(item);
        candidatesText = M2Json.CanonicalText(candidates);
    }

    private static Dictionary<string, object> CaptureUg11RefConvSolver(Sketch sketch)
    {
        if (sketch == null)
            throw new M2ModelException("MODEL_READ_FAILED",
                "F11 target Sketch is unavailable for solver status readback");
        int degreesOfFreedom;
        Sketch.Status status;
        try { status = sketch.GetStatus(out degreesOfFreedom); }
        catch (Exception ex)
        {
            throw new M2ModelException("MODEL_READ_FAILED",
                "could not read cached F11 Sketch status (" + ex.GetType().Name + ")");
        }
        string statusText = status.ToString();
        string assessment = String.Equals(statusText, "NotEvaluated", StringComparison.Ordinal)
            ? "NOT_EVALUATED"
            : Ug11RefConvSolverSeverity(statusText) > 0
                ? "SOLVER_ERROR_STATUS"
                : Ug11RefConvSolverIsEvaluatedValid(statusText, degreesOfFreedom)
                    ? "CACHED_STATUS_ONLY"
                    : "UNSUPPORTED_SOLVER_STATUS";
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", statusText },
            { "degrees_of_freedom", degreesOfFreedom },
            { "assessment", assessment },
            { "calculate_status_called", false }
        };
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
                record["associated_dimension_tag"] = before.AssociatedDimensionTag;
                record["associated_dimension_journal_id"] = before.AssociatedDimensionId;
                record["computed_size_before"] = before.ComputedSizeBefore;
                record["computed_size_after"] = after != null ? after.ComputedSizeBefore : before.ComputedSizeAfter;
                record["computed_size_preserved"] = after != null &&
                    before.ComputedSizeBefore.HasValue && after.ComputedSizeBefore.HasValue &&
                    Ug11RefConvNearlyEqual(before.ComputedSizeBefore.Value, after.ComputedSizeBefore.Value);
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

    private static bool Ug11RefConvFinitePoint(Point3d point)
    {
        return Ug11P2ReadSupport.IsFinite(point.X) &&
            Ug11P2ReadSupport.IsFinite(point.Y) &&
            Ug11P2ReadSupport.IsFinite(point.Z);
    }

    private static bool Ug11RefConvFiniteVector(Vector3d vector)
    {
        return Ug11P2ReadSupport.IsFinite(vector.X) &&
            Ug11P2ReadSupport.IsFinite(vector.Y) &&
            Ug11P2ReadSupport.IsFinite(vector.Z);
    }

    private static double Ug11RefConvVectorLength(Vector3d vector)
    {
        return Math.Sqrt(vector.X * vector.X + vector.Y * vector.Y + vector.Z * vector.Z);
    }
#endif
}
