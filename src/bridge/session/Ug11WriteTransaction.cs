using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NxSketchMcp.M2;

// Unconnected transaction primitive for the future UG11 direct adapter.
// The caller must establish ownership, exclusive identity, a complete-enough
// operation-specific snapshot, and verified callbacks before this can be used.
internal static class Ug11WriteTransaction
{
    internal static M3ExecutionResult Execute(Session session, string revision,
        Func<bool> revalidate, Func<Dictionary<string, object>> mutateAndUpdate,
        Func<bool> verifyApplied, Func<bool> verifyRestored, Func<string> currentRevision)
    {
        if (session == null || revalidate == null || mutateAndUpdate == null || verifyApplied == null || verifyRestored == null || currentRevision == null)
            return Result("UNCHANGED", revision, null, "INVALID_PLAN", "transaction inputs are incomplete");
        try
        {
            // Revalidation may have refreshed the binding revision. Leave it
            // unset so the bridge uses the binding's current value instead of
            // writing the stale plan revision back into the binding.
            if (!revalidate()) return Result("UNCHANGED", null, null, "STALE_PLAN", "plan preconditions changed");
        }
        catch (Exception ex)
        {
            Dictionary<string, object> evidence = FailureEvidence("precondition", ex);
            return Result("UNKNOWN", null, evidence, "PRECONDITION_READ_UNKNOWN", "precondition read could not establish model state (" + Describe(ex) + ")");
        }

        Session.UndoMarkId mark;
        try { mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "UG11 bounded native operation"); }
        catch (Exception ex)
        { return Result("UNCHANGED", revision, null, "UNDO_MARK_FAILED", "NX did not establish an undo mark (" + Describe(ex) + ")"); }

        M3ExecutionResult outcome;
        string phase = "mutate_and_update";
        try
        {
            Dictionary<string, object> evidence = mutateAndUpdate();
            phase = "verify_applied";
            if (!verifyApplied()) throw new InvalidOperationException("fresh verification did not establish the requested result");
            phase = "refresh_revision";
            string appliedRevision = currentRevision();
            if (String.IsNullOrEmpty(appliedRevision)) throw new InvalidOperationException("fresh revision is unavailable");
            outcome = Result("APPLIED", appliedRevision, evidence, null, null);
        }
        catch (Exception ex)
        {
            bool restored = false;
            string restoredRevision = null;
            string rollbackFailure = null;
            try
            {
                session.UndoToMark(mark, null);
                restored = verifyRestored();
                if (restored)
                {
                    restoredRevision = currentRevision();
                    restored = !String.IsNullOrEmpty(restoredRevision);
                }
            }
            catch (Exception recovery) { restored = false; rollbackFailure = Describe(recovery); }
            Dictionary<string, object> failure = FailureEvidence(phase, ex);
            if (rollbackFailure != null) failure["recovery_error"] = rollbackFailure;
            outcome = restored
                ? Result("ROLLED_BACK", restoredRevision, failure, "OPERATION_FAILED", "operation failed and the original state was verified (" + Describe(ex) + ")")
                : Result("UNKNOWN", null, failure, "OPERATION_OUTCOME_UNKNOWN", "operation failed and the original state could not be verified (" + Describe(ex) +
                    (rollbackFailure == null ? ")" : "; recovery: " + rollbackFailure + ")"));
        }
        if (outcome.State == "UNKNOWN")
        {
            if (outcome.Result == null) outcome.Result = new Dictionary<string, object>();
            outcome.Result["undo_mark_id"] = mark.ToString();
            outcome.Result["undo_mark_retained"] = true;
            return outcome;
        }
        try { session.DeleteUndoMark(mark, null); }
        catch (Exception ex)
        {
            Dictionary<string, object> evidence = outcome.Result ?? new Dictionary<string, object>();
            evidence["undo_mark_id"] = mark.ToString();
            evidence["undo_mark_cleanup"] = "unknown";
            return Result("UNKNOWN", outcome.RevisionId, evidence, "UNDO_CLEANUP_UNKNOWN", "undo mark cleanup failed (" + Describe(ex) + ")");
        }
        return outcome;
    }

    private static M3ExecutionResult Result(string state, string revision, Dictionary<string, object> evidence, string code, string message)
    {
        return new M3ExecutionResult { State = state, RevisionId = revision, Result = evidence,
            ErrorCode = code, ErrorMessage = message };
    }

    private static string Describe(Exception ex)
    {
        M2ModelException model = ex as M2ModelException;
        if (model != null)
        {
            string nxCode = ModelNxErrorCode(model);
            return "model error " + model.Code + (nxCode == null ? String.Empty : ", NX error " + nxCode);
        }
        NXException native = ex as NXException;
        return native == null ? ex.GetType().Name : "NX error " + native.ErrorCode.ToString(CultureInfo.InvariantCulture);
    }

    private static Dictionary<string, object> FailureEvidence(string phase, Exception ex)
    {
        Dictionary<string, object> evidence = new Dictionary<string, object> {
            { "operation_phase", phase }, { "exception_type", ex.GetType().Name }
        };
        M2ModelException model = ex as M2ModelException;
        if (model != null)
        {
            evidence["model_error_code"] = model.Code;
            string nxCode = ModelNxErrorCode(model);
            if (nxCode != null) evidence["nx_error_code"] = nxCode;
            // Only emit known, fixed internal diagnostics. Never copy arbitrary
            // exception messages, which may contain model or user data.
            string[] known = {
                "only linear curves are supported", "constraint inventory unavailable",
                "constraint identity unavailable", "geometric operands unavailable",
                "geometric operand identity unavailable", "dimension operands unavailable",
                "dimension operand identity unavailable", "unknown native sketch constraint class",
                "constraint enumeration returned null", "dimension has no native identity",
                "dimension operand has no native identity", "body has no native journal identity",
                "face has no native journal identity", "edge has no native journal identity",
                "original body is missing", "body identity is ambiguous",
                "preservation requires a native solid body", "preservation supports only identified planar faces",
                "preservation supports only identified straight edges", "face NX and UF surface types disagree",
                "face edge identity is unavailable", "edge face identity is unavailable",
                "solid has no bounded face/edge topology", "non-finite edge vertex", "original body tag no longer resolves",
                "body tag is ambiguous", "body edge geometry is ambiguous", "body face geometry is ambiguous",
                "planar face normal is unavailable", "planar face boundary is unavailable", "face edge geometry is unavailable",
                "edge face geometry is unavailable", "solid edge does not have two adjacent faces",
                "ug11 verification sketch state", "ug11 verification prior body", "ug11 verification preserved objects",
                "ug11 verification feature additions", "ug11 verification body count", "ug11 verification sketch inventory",
                "ug11 verification sketch frame", "ug11 verification sketch solver", "ug11 verification sketch geometry",
                "ug11 verification sketch constraints", "ug11 verification sketch dimensions", "ug11 verification extrude",
                "feature has no native identity or type", "body bounding box is not finite", "body volume is not finite"
            };
            foreach (string detail in known)
                if (!String.IsNullOrEmpty(model.Message) && model.Message.IndexOf(detail, StringComparison.Ordinal) >= 0)
                { evidence["model_error_detail"] = detail; break; }
        }
        NXException native = ex as NXException;
        if (native != null) evidence["nx_error_code"] = native.ErrorCode.ToString(CultureInfo.InvariantCulture);
        return evidence;
    }

    private static string ModelNxErrorCode(M2ModelException model)
    {
        object raw;
        if (model.Diagnostics == null || !model.Diagnostics.TryGetValue("nx_error_code", out raw) || raw == null)
            return null;
        int value;
        string text = Convert.ToString(raw, CultureInfo.InvariantCulture);
        return Int32.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
            ? value.ToString(CultureInfo.InvariantCulture) : null;
    }
}
