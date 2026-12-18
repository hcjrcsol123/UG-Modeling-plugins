using System;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

// Known native dependency checks for the narrow experimental adapter. These do
// not enumerate non-part external files. The public workflow must require the
// caller to confirm independent provenance for saved_independent_copy.
internal static class Ug11WriteScope
{
    internal static void Validate(Session session, Part part, bool allowSwept = false)
    {
        if (session == null || part == null || session.Parts.Work == null || session.Parts.Work.Tag != part.Tag)
            throw new M2ModelException("STALE_BINDING", "active work part changed");
        BasePart[] loadedParts = session.Parts.ToArray();
        if (loadedParts == null || loadedParts.Length != 1 || loadedParts[0] == null || loadedParts[0].Tag != part.Tag)
            throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "experimental write requires exactly one loaded work part");
        TaggedObject[] pendingDeletes = session.UpdateManager.GetObjectsOnDeleteList();
        if (pendingDeletes == null)
            throw new M2ModelException("MODEL_READ_FAILED", "session delete-list state is unavailable");
        if (pendingDeletes.Length != 0)
            throw new M2ModelException("NX_BUSY", "session has pending update deletions; no write was attempted");
        if (session.Parts.WorkComponent != null || (part.ComponentAssembly != null && part.ComponentAssembly.RootComponent != null))
            throw new M2ModelException("ASSEMBLY_UNSUPPORTED", "work part must be standalone");
        if (!part.IsFullyLoaded || part.IsReadOnly || part.PartUnits != BasePart.Units.Millimeters)
            throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "work part must be fully loaded, writable and in millimeters");
        Part[] children = part.GetInterpartChildren(), parents = part.GetInterpartParents();
        string[] refs = part.Expressions.GetInterpartReferences();
        if (children == null || parents == null || refs == null)
            throw new M2ModelException("MODEL_READ_FAILED", "interpart dependency inventory is unavailable");
        if (children.Length != 0 || parents.Length != 0 || refs.Length != 0)
            throw new M2ModelException("EXTERNAL_REFERENCE_UNSUPPORTED", "interpart references are outside the UG11 write scope");
        Tag udo = Tag.Null;
        UFSession.GetUFSession().Obj.CycleObjsInPart(part.Tag, UFConstants.UF_user_defined_object_type, ref udo);
        if (udo != Tag.Null)
            throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "user-defined objects are outside the UG11 write scope");
        foreach (Expression expression in part.Expressions.ToArray())
            if (expression == null || expression.IsInterpartExpression)
                throw new M2ModelException("EXTERNAL_REFERENCE_UNSUPPORTED", "interpart expression or unknown expression is present");
        foreach (Feature feature in part.Features.GetFeatures())
        {
            if (feature == null || feature.IsOccurrence || feature.OwningPart == null || feature.OwningPart.Tag != part.Tag)
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "feature ownership cannot be established");
            string type = feature.FeatureType ?? String.Empty;
            bool isHelical = Ug11P2ReadSupport.IsHelicalThreadFeature(feature);
            bool isSkin = String.Equals(type, "SKIN", StringComparison.Ordinal);
            bool isDatumPlane = type == "DATUM_PLANE" || type == "ABSOLUTE_DATUM_PLANE" || (feature is DatumPlaneFeature);
            bool isProjectCurve = String.Equals(type, "CPROJ", StringComparison.OrdinalIgnoreCase) || (feature is ProjectCurve);
            bool isRevolve = type == "SWP104" || type == "REVOLVE" || (feature is Revolve);
            bool isBoolean = type == "UNITE" || type == "SUBTRACT" || type == "INTERSECT" || type == "BOOLEAN" || (feature is BooleanFeature);
            bool isChamfer = String.Equals(type, "CHAMFER", StringComparison.OrdinalIgnoreCase) || (feature is Chamfer);
            bool isBlock = String.Equals(type, "BLOCK", StringComparison.OrdinalIgnoreCase) || (feature is Block);
            if (!isHelical && (feature is Swept || isSkin))
            {
                if (!allowSwept)
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION", "this write cannot verify existing Swept definitions; create its inputs before sweeping");
                if (!isSkin || !(feature is Swept))
                    throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "unsupported native feature type " + type);
            }
            else if (!isHelical && type != "DATUM_CSYS" && type != "BREP" && type != "SKETCH" && type != "EXTRUDE" && !isBlock && !isDatumPlane && !isProjectCurve && !isRevolve && !isBoolean && !isChamfer &&
                !Ug11P2ReadSupport.IsEdgeBlendFeature(feature) && !Ug11P2ReadSupport.IsMirrorFeature(feature) &&
                !Ug11P2ReadSupport.IsPatternFeature(feature) && !Ug11P2ReadSupport.IsHoleFeature(feature) &&
                !Ug11P2ReadSupport.IsV3CompositionCurveFeature(feature))
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "unsupported native feature type " + type);
            Feature[] featureParents = feature.GetParents();
            if (featureParents == null) throw new M2ModelException("MODEL_READ_FAILED", "feature parents unavailable");
            foreach (Feature parent in featureParents)
                if (parent == null || parent.IsOccurrence || parent.OwningPart == null || parent.OwningPart.Tag != part.Tag)
                    throw new M2ModelException("EXTERNAL_REFERENCE_UNSUPPORTED", "feature has an external or unknown parent");
        }
    }

    internal static string CaptureBody(Part part, string journalId)
    {
        if (String.IsNullOrEmpty(journalId)) return null;
        Body found = null;
        foreach (Body body in part.Bodies.ToArray())
            if (body != null && String.Equals(body.JournalIdentifier, journalId, StringComparison.Ordinal))
            {
                if (found != null) throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "body identity is ambiguous");
                found = body;
            }
        if (found == null) throw new M2ModelException("STALE_BINDING", "original body is missing");
        return M2Json.CanonicalText(Ug11P2ReadSupport.CaptureBodySessionSignature(part, found));
    }

    // This Tag is valid only in the current bound NX session. It is never used
    // as a persistent identity after save/reopen or across binding epochs.
    internal static string CaptureBodyByTag(Part part, Tag bodyTag)
    {
        if (bodyTag == Tag.Null) return null;
        Body found = null;
        Body[] bodies = part.Bodies.ToArray();
        if (bodies == null) throw new M2ModelException("MODEL_READ_FAILED", "body inventory is unavailable");
        foreach (Body body in bodies)
            if (body != null && body.Tag == bodyTag)
            {
                if (found != null) throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "body tag is ambiguous");
                found = body;
            }
        if (found == null) throw new M2ModelException("STALE_BINDING", "original body tag no longer resolves");
        return M2Json.CanonicalText(Ug11P2ReadSupport.CaptureBodySessionSignature(part, found));
    }
}
