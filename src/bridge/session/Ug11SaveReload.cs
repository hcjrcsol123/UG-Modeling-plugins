using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using NXOpen;
using NXOpen.UF;

// Native mechanics only. The caller owns binding validation, semantic comparison,
// transaction state, and rebinding after a verified reopen.
internal sealed class Ug11SaveReloadResult
{
    internal string State;
    internal Part Part;
    internal string Phase;
    internal string ErrorCode;
    internal Dictionary<string, object> Evidence = new Dictionary<string, object>();
}

internal static class Ug11SaveReload
{
    internal static Ug11SaveReloadResult SaveReload(Session session, Part source, string newAbsoluteTarget)
    {
        return SaveReload(session, source, newAbsoluteTarget, false);
    }

    // Choose the close/open path before dispatch. It is never a fallback after
    // a failed Reopen, whose side effects must be investigated separately.
    internal static Ug11SaveReloadResult SaveReload(Session session, Part source, string newAbsoluteTarget, bool useExplicitCloseOpen)
    {
        Ug11SaveReloadResult result = new Ug11SaveReloadResult { State = "REJECTED", Phase = "preflight" };
        string sourcePath;
        string targetPath;
        Part current;
        try
        {
            if (session == null || source == null || String.IsNullOrWhiteSpace(newAbsoluteTarget) ||
                !Path.IsPathRooted(newAbsoluteTarget))
                return Fail(result, "INVALID_REQUEST");
            targetPath = Path.GetFullPath(newAbsoluteTarget);
            sourcePath = Path.GetFullPath(source.FullPath);
            if (!String.Equals(targetPath, newAbsoluteTarget, StringComparison.OrdinalIgnoreCase) ||
                !String.Equals(Path.GetExtension(targetPath), ".prt", StringComparison.OrdinalIgnoreCase))
                return Fail(result, "INVALID_TARGET_PATH");
            if (String.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase))
                return Fail(result, "TARGET_IS_SOURCE_PART");
            if (!File.Exists(sourcePath)) return Fail(result, "SOURCE_PART_NOT_FOUND");
            if (!Directory.Exists(Path.GetDirectoryName(targetPath))) return Fail(result, "TARGET_DIRECTORY_NOT_FOUND");
            if (File.Exists(targetPath) || Directory.Exists(targetPath)) return Fail(result, "TARGET_ALREADY_EXISTS");
            current = session.Parts.Work;
            if (current == null || current.Tag != source.Tag) return Fail(result, "STALE_BINDING");
            result.Evidence["source_path"] = sourcePath;
        }
        catch (NXException ex) { RecordException(result, ex); return Fail(result, "PREFLIGHT_FAILED"); }
        catch (Exception ex) { RecordException(result, ex); return Fail(result, "PREFLIGHT_FAILED"); }

        // From dispatch onward even an exception may follow a partial filesystem
        // or session change. The caller must halt and inspect, not retry.
        result.State = "UNKNOWN";
        result.Phase = "save_as";
        result.Evidence["save_attempted"] = true;
        result.Evidence["reload_method"] = useExplicitCloseOpen ? "close_open" : "reopen";
        try
        {
            using (PartSaveStatus status = source.SaveAs(targetPath))
            {
                if (status == null) return Fail(result, "SAVE_STATUS_MISSING");
                result.Evidence["unsaved_part_count"] = status.NumberUnsavedParts;
                result.Evidence["unsaved_object_count"] = status.NumberUnsavedObjects;
                if (status.NumberUnsavedParts != 0 || status.NumberUnsavedObjects != 0)
                    return Fail(result, "SAVE_INCOMPLETE");
            }
            result.Phase = "verify_saved_identity";
            result.Evidence["target_file_exists"] = File.Exists(targetPath);
            result.Evidence["source_file_exists"] = File.Exists(sourcePath);
            if (!(bool)result.Evidence["target_file_exists"] || !(bool)result.Evidence["source_file_exists"])
                return Fail(result, "SAVE_FILE_IDENTITY_UNKNOWN");
            current = session.Parts.Work;
            if (current == null || !SamePath(current.FullPath, targetPath))
                return Fail(result, "SAVED_WORK_PART_IDENTITY_UNKNOWN");
            bool modified = UFSession.GetUFSession().Part.IsModified(current.Tag);
            result.Evidence["modified_after_save"] = modified;
            if (modified) return Fail(result, "SAVED_PART_MODIFIED");

            if (useExplicitCloseOpen)
            {
                Tag savedTag = current.Tag;
                result.Phase = "close";
                current.Close(BasePart.CloseWholeTree.False, BasePart.CloseModified.DontCloseModified, null);
                result.Phase = "verify_closed";
                foreach (BasePart openPart in session.Parts.ToArray())
                    if (openPart != null && (openPart.Tag == savedTag || SamePath(openPart.FullPath, targetPath)))
                        return Fail(result, "SAVED_PART_STILL_OPEN");
                result.Evidence["target_unloaded_after_close"] = true;

                result.Phase = "open";
                PartLoadStatus loadStatus = null;
                BasePart opened;
                try
                {
                    opened = session.Parts.OpenBaseDisplay(targetPath, out loadStatus);
                    if (opened != null)
                        result.Evidence["modified_immediately_after_open"] = UFSession.GetUFSession().Part.IsModified(opened.Tag);
                    if (opened == null || loadStatus == null) return Fail(result, "OPEN_STATUS_MISSING");
                    result.Evidence["unloaded_part_count"] = loadStatus.NumberUnloadedParts;
                    if (loadStatus.NumberUnloadedParts != 0) return Fail(result, "OPEN_INCOMPLETE");
                    Part work = session.Parts.Work;
                    if (work == null || work.Tag != opened.Tag)
                        return Fail(result, "OPENED_WORK_PART_IDENTITY_UNKNOWN");
                }
                finally { if (loadStatus != null) loadStatus.Dispose(); }
            }
            else
            {
                result.Phase = "reopen";
                using (PartReopenReport report = Reopen(current))
                {
                    Part reopened = session.Parts.Work;
                    if (reopened != null)
                        result.Evidence["modified_immediately_after_open"] = UFSession.GetUFSession().Part.IsModified(reopened.Tag);
                    if (report == null) return Fail(result, "REOPEN_REPORT_MISSING");
                    result.Evidence["could_not_reset_work_part"] = report.CouldNotResetWorkPart;
                    if (report.CouldNotResetWorkPart) return Fail(result, "REOPEN_WORK_PART_RESET_FAILED");
                    PartReopenStatus[] statuses = report.GetStatuses();
                    int count = report.NumberReopenParts;
                    result.Evidence["reopen_part_count"] = count;
                    try
                    {
                        if (statuses == null || count < 1 || statuses.Length != count)
                            return Fail(result, "REOPEN_STATUS_MISSING");
                        foreach (PartReopenStatus status in statuses)
                        {
                            if (status == null) return Fail(result, "REOPEN_STATUS_MISSING");
                            if (status.CouldNotClose || status.LoadStatus != 0)
                            {
                                result.Evidence["reopen_could_not_close"] = status.CouldNotClose;
                                result.Evidence["reopen_load_status"] = status.LoadStatus;
                                return Fail(result, "REOPEN_PART_FAILED");
                            }
                        }
                    }
                    finally
                    {
                        if (statuses != null)
                            foreach (PartReopenStatus status in statuses)
                                if (status != null) status.Dispose();
                    }
                }
            }
            result.Phase = "verify_reopened_identity";
            Part active = session.Parts.Work;
            if (active == null || !active.IsFullyLoaded || !SamePath(active.FullPath, targetPath) || !File.Exists(sourcePath))
                return Fail(result, "REOPENED_WORK_PART_IDENTITY_UNKNOWN");
            result.Part = active;
            result.State = "SAVED_REOPENED";
            result.Phase = "complete";
            return result;
        }
        catch (NXException ex) { RecordException(result, ex); return Fail(result, "NX_OPERATION_FAILED"); }
        catch (Exception ex) { RecordException(result, ex); return Fail(result, "OPERATION_FAILED"); }
    }

    private static PartReopenReport Reopen(Part part)
    {
        PartReopenReport report;
        BasePart reopened = part.Reopen(BasePart.CloseWholeTree.False,
            BasePart.CloseModified.CloseModified, null, out report);
        if (reopened == null)
        {
            if (report != null) report.Dispose();
            return null;
        }
        return report;
    }

    private static bool SamePath(string left, string right)
    {
        return !String.IsNullOrEmpty(left) && !String.IsNullOrEmpty(right) &&
            String.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
    }

    private static Ug11SaveReloadResult Fail(Ug11SaveReloadResult result, string code)
    {
        result.ErrorCode = code;
        return result;
    }

    private static void RecordException(Ug11SaveReloadResult result, Exception ex)
    {
        result.Evidence["exception_type"] = ex.GetType().Name;
        NXException nx = ex as NXException;
        if (nx != null) result.Evidence["nx_error_code"] = nx.ErrorCode.ToString(CultureInfo.InvariantCulture);
    }
}
