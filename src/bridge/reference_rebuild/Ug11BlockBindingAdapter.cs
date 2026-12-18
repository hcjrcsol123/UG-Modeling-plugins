#if UG11_DIRECT || UG11_NATIVE_TRIAL
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;
using M2NxBridge;
using Read = Ug11P2ReadSupport;
using Map = System.Collections.Generic.Dictionary<string, object>;

public sealed partial class M2OpenModelAdapter : IV3BlockBindingAdapter
{
    private sealed class UnknownOperationException : Exception
    {
        internal UnknownOperationException(string message) : base(message) { }
    }

    private sealed class V3BlockState
    {
        internal State Binding;
        internal V3BlockBindingRequest Request;
        internal string Revision;
        internal V3BlockReading Before, After;
    }

    private sealed class V3BlockReading
    {
        internal V3ParameterBinding.Snapshot[] Parameters;
        internal Map Evidence;
        internal double[] Values, Box;
        internal double Volume;
        internal string Semantic, Preservation;
        internal bool Dirty;
    }

    private static bool BlockDirty(State state)
    {
        try { return UFSession.GetUFSession().Part.IsModified(state.Part.Tag); }
        catch (Exception ex) { throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", ex.Message); }
    }

    private static V3BlockReading CaptureBlock(M2ModelBinding binding, State state, V3BlockBindingRequest request, bool preflight)
    {
        bool dirty;
        try { dirty = ConsumeOrCaptureDirtyBefore(state); }
        catch (Exception ex) { throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", ex.Message); }
        try
        {
            if (preflight)
            {
                if (binding.ArtifactScope != "saved_independent_copy" || binding.IsReadOnly)
                    throw new M2ModelException("UNSUPPORTED_MODEL", "block binding requires a writable saved independent copy");
                if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "a sketch is active");
                Ug11WriteScope.Validate(state.Session, state.Part);
            }
            Map inventory = Capture(binding, state);
            if (preflight && binding.RevisionId != request.RevisionId)
                throw new M2ModelException("STALE_REVISION", "work part changed since the requested revision");
            // Both sketch support and Extrude builders are destroyed before this read mark is undone.
            V3BlockReading reading = Read.ReadWithUndoMark(state.Part, "M3_ANALYSIS_STATE_UNKNOWN", delegate {
                return V3ReadBlock(state.Part, request, inventory);
            });
            reading.Dirty = dirty;
            // Capture sets CanonicalSnapshot from Ug11InventoryRevision.SemanticProjection.
            // The single body's volume is compared separately with numeric tolerance.
            reading.Semantic = binding.CanonicalSnapshot;
            reading.Preservation = V3Preservation(inventory, reading);
            return reading;
        }
        finally
        {
            if (BlockDirty(state) != dirty)
                throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "block readback changed the part dirty state");
        }
    }

    public V3BlockBindingSnapshot PrepareBlockBinding(M2ModelBinding binding, V3BlockBindingRequest request)
    {
        if (request == null || (request.Action != "bind" && request.Action != "edit_width" && request.Action != "edit_x"))
            throw new M2ModelException("INVALID_REQUEST", "unsupported block binding action");
        if (request.Action == "bind" ? request.ValueText != null : String.IsNullOrWhiteSpace(request.ValueText))
            throw new M2ModelException("INVALID_REQUEST", "bind takes no value; edits require a positive value");
        double value = request.Action == "bind" ? 0.0 : ParsePositiveMillimeters(request.ValueText, "value_text");
        State state = Require(binding);
        string reason;
        if (!IsBindingCurrent(binding, out reason)) throw new M2ModelException("STALE_BINDING", reason);
        if (!String.Equals(binding.RevisionId, request.RevisionId, StringComparison.Ordinal))
            throw new M2ModelException("STALE_REVISION", "revision differs before block preparation");
        V3BlockBindingRequest copy = V3CopyRequest(request);
        V3BlockReading before = CaptureBlock(binding, state, copy, true);
        V3RequireFormulaState(before, request.Action != "bind");
        if (request.Action == "bind" && !Read.NearlyEqual(before.Values[3], before.Values[2] * 2.0 / 3.0))
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "initial height must already equal width * 2 / 3");
        if (request.Action != "bind" && Read.NearlyEqual(value, before.Values[request.Action == "edit_x" ? 0 : 2]))
            throw new M2ModelException("INVALID_VALUE", "edit must change the selected parameter");
        V3BlockState plan = new V3BlockState { Binding = state, Request = copy, Revision = binding.RevisionId,
            Before = before };
        return new V3BlockBindingSnapshot { RevisionId = plan.Revision, AdapterState = plan,
            PublicView = new Map { { "action", copy.Action }, { "value_text", copy.ValueText }, { "before", before.Evidence } } };
    }

    public M2ParameterExecutionResult ExecuteBlockBinding(M2ModelBinding binding, V3BlockBindingSnapshot prepared)
    {
        Map evidence = new Map(StringComparer.Ordinal);
        V3BlockState plan = prepared == null ? null : prepared.AdapterState as V3BlockState;
        State state = Require(binding);
        string reason;
        if (plan == null || plan.Binding != state || plan.After != null || prepared.RevisionId != plan.Revision)
            return CompositionResult("UNCHANGED", binding.RevisionId, evidence, "INVALID_PLAN", "block plan is invalid or already executed");
        if (!IsBindingCurrent(binding, out reason) || binding.RevisionId != plan.Revision)
            return CompositionResult("UNCHANGED", binding.RevisionId, evidence, "STALE_BINDING", reason ?? "revision changed");
        V3BlockReading current;
        try
        {
            current = CaptureBlock(binding, state, plan.Request, true);
            if (!V3BlockEqual(current, plan.Before))
                return CompositionResult("UNCHANGED", binding.RevisionId, evidence, "STALE_REVISION", "block state changed after preparation");
        }
        catch (M2ModelException ex)
        {
            if (Read.IsUnknownClassError(ex, "M3_ANALYSIS_STATE_UNKNOWN")) throw;
            return CompositionResult("UNCHANGED", binding.RevisionId, evidence, ex.Code, ex.Message);
        }
        Session.UndoMarkId mark;
        try { mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible, "V3 block parameter binding"); }
        catch (Exception ex) { return CompositionResult("UNCHANGED", binding.RevisionId, evidence, "UPDATE_FAILED", ex.Message); }
        string error = null;
        V3BlockReading after = null;
        try
        {
            if (plan.Request.Action == "bind")
            {
                string[] names = V3BlockNames();
                // Apply re-reads each native consumer before renaming its expression.
                for (int i = 0; i < 5; i++)
                {
                    V3ParameterBinding.Apply(state.Part, current.Parameters[i], names[i],
                        i == 3 ? "v3_width*2/3" : current.Parameters[i].Formula);
                }
            }
            else
            {
                int index = plan.Request.Action == "edit_x" ? 0 : 2;
                V3ParameterBinding.Apply(state.Part, current.Parameters[index], V3BlockNames()[index], plan.Request.ValueText.Trim());
            }
            int errors = state.Session.UpdateManager.DoUpdate(mark);
            evidence["update_error_count"] = errors;
            if (errors != 0) throw new M2ModelException("UPDATE_FAILED", "NX update returned errors");
            after = CaptureBlock(binding, state, plan.Request, false);
            V3RequireFormulaState(after, true);
            V3RequireExpected(plan.Before, after, plan.Request);
            if (after.Preservation != plan.Before.Preservation)
                throw new M2ModelException("PRESERVATION_FAILED", "native history, associations or non-target expressions changed");
            evidence["before"] = plan.Before.Evidence;
            evidence["after"] = after.Evidence;
            evidence["preservation_verified"] = true;
            evidence["readback_verified"] = true;
        }
        catch (Exception ex)
        {
            if (Read.IsUnknownClassError(ex, "M3_ANALYSIS_STATE_UNKNOWN")) throw;
            error = ex.GetType().Name + ": " + ex.Message;
        }
        if (error == null)
        {
            state.Session.DeleteUndoMark(mark, null);
            plan.After = after;
            return CompositionResult("APPLIED", binding.RevisionId, evidence, null, null);
        }
        evidence["operation_error"] = error;
        try
        {
            state.Session.UndoToMarkWithStatus(mark, "V3 block binding rollback");
            int errors = state.Session.UpdateManager.DoUpdate(mark);
            evidence["rollback_update_error_count"] = errors;
            bool same = errors == 0 && V3BlockEqual(CaptureBlock(binding, state, plan.Request, false), plan.Before);
            evidence["rollback_readback_verified"] = same;
            if (same)
            {
                state.Session.DeleteUndoMark(mark, null);
                return CompositionResult("ROLLED_BACK", binding.RevisionId, evidence, "EDIT_NOT_VERIFIED", error);
            }
        }
        catch (Exception ex) { throw new UnknownOperationException(error + "; rollback failed: " + ex.Message); }
        throw new UnknownOperationException(error + "; rollback readback did not match the original block");
    }

    public M2PartVerificationResult VerifyBlockBinding(M2ModelBinding binding, V3BlockBindingSnapshot prepared)
    {
        State state = Require(binding);
        V3BlockState plan = prepared == null ? null : prepared.AdapterState as V3BlockState;
        string reason;
        if (plan == null || plan.Binding != state || plan.After == null || !IsBindingCurrent(binding, out reason))
            throw new M2ModelException("INVALID_PLAN", "no successful current block plan to verify");
        V3BlockReading actual = CaptureBlock(binding, state, plan.Request, false);
        bool same = V3BlockEqual(actual, plan.After) && actual.Preservation == plan.Before.Preservation;
        Map detail = new Map { { "fresh_native_readback", actual.Evidence }, { "matches_execute", same } };
        Map checks = new Map();
        foreach (string key in new string[] { "bindings", "geometry", "history", "non_target_preservation" })
            checks[key] = new Map { { "status", same ? "VERIFIED" : "MISMATCH" }, { "detail", detail } };
        return new M2PartVerificationResult { Verified = same, RevisionId = binding.RevisionId, Checks = checks,
            ErrorCode = same ? null : "PART_VERIFICATION_FAILED", ErrorMessage = same ? null : "fresh block readback differs from execute" };
    }

    private static V3BlockBindingRequest V3CopyRequest(V3BlockBindingRequest r)
    {
        return new V3BlockBindingRequest { RevisionId = r.RevisionId, SketchId = r.SketchId, XConstraintId = r.XConstraintId,
            YConstraintId = r.YConstraintId, WidthConstraintId = r.WidthConstraintId, HeightConstraintId = r.HeightConstraintId,
            ExtrudeFeatureId = r.ExtrudeFeatureId, BodyId = r.BodyId, Action = r.Action, ValueText = r.ValueText };
    }
    private static string[] V3BlockNames() { return new string[] { "v3_x", "v3_y", "v3_width", "v3_height", "v3_depth" }; }

    private static V3BlockReading V3ReadBlock(Part part, V3BlockBindingRequest request, Map inventory)
    {
        Sketch[] sketches = part.Sketches.ToArray();
        Body[] bodies = part.Bodies.ToArray();
        Feature[] features = part.Features.GetFeatures();
        if (sketches == null || sketches.Length != 1 || bodies == null || bodies.Length != 1 || features == null)
            throw new M2ModelException("UNSUPPORTED_MODEL", "block smoke requires one sketch and one body");
        Sketch sketch = Read.FindSketch(part, request.SketchId);
        Feature feature = Read.FindFeature(part, request.ExtrudeFeatureId);
        Body body = Read.FindBody(part, request.BodyId);
        if (sketch.Feature == null || !body.IsSolidBody) throw new M2ModelException("UNSUPPORTED_MODEL", "sketch history and solid body are required");
        Feature[] sketchParents = sketch.Feature.GetParents();
        DatumCsys internalDatum = sketchParents != null && sketchParents.Length == 1 ? sketchParents[0] as DatumCsys : null;
        Feature[] datumParents = internalDatum == null ? null : internalDatum.GetParents();
        DatumPlaneFeature externalDatum = datumParents != null && datumParents.Length == 1 ? datumParents[0] as DatumPlaneFeature : null;
        if (internalDatum == null || externalDatum == null)
            throw new M2ModelException("UNSUPPORTED_MODEL", "block requires the unique datum-to-sketch history chain");
        Tag originTag = Ug11SweepSupport.V3ReadDatumSupportedSketchAudited(part, sketch, internalDatum, externalDatum);
        HashSet<string> allowed = new HashSet<string>(StringComparer.Ordinal) {
            externalDatum.Tag.ToString(), internalDatum.Tag.ToString(), sketch.Feature.Tag.ToString(), feature.Tag.ToString() };
        HashSet<string> actual = new HashSet<string>(StringComparer.Ordinal);
        foreach (Feature f in features)
            if (!Ug11SweepSupport.F21InPart(part, f) || !allowed.Contains(f.Tag.ToString()) || !actual.Add(f.Tag.ToString()))
                throw new M2ModelException("UNSUPPORTED_MODEL", "block history has an extra, duplicate or external feature");
        // Some NX enumerations omit internal features. Its actual native graph
        // was independently checked above even when it is not listed here.
        if (!actual.Contains(externalDatum.Tag.ToString()) || !actual.Contains(sketch.Feature.Tag.ToString()) || !actual.Contains(feature.Tag.ToString()))
            throw new M2ModelException("UNSUPPORTED_MODEL", "block history is incomplete");
        Feature[] parents = feature.GetParents();
        BodyFeature solidFeature = feature as BodyFeature;
        Body[] featureBodies = solidFeature == null ? null : solidFeature.GetBodies();
        bool sketchParent = parents != null && parents.Length == 1 && parents[0] != null && parents[0].Tag == sketch.Feature.Tag;
        if (!sketchParent || featureBodies == null || featureBodies.Length != 1 || featureBodies[0] == null || featureBodies[0].Tag != body.Tag)
            throw new M2ModelException("UNSUPPORTED_MODEL", "Extrude must consume the sketch and own the selected body");
        Point3d origin = sketch.Origin;
        Matrix3x3 axes = sketch.Orientation.Element;
        if (!Read.NearlyEqual(origin.X, 0) || !Read.NearlyEqual(origin.Y, 0) || !Read.NearlyEqual(origin.Z, 0) ||
            !Read.NearlyEqual(axes.Xx, 1) || !Read.NearlyEqual(axes.Xy, 0) || !Read.NearlyEqual(axes.Xz, 0) ||
            !Read.NearlyEqual(axes.Yx, 0) || !Read.NearlyEqual(axes.Yy, 1) || !Read.NearlyEqual(axes.Yz, 0) ||
            !Read.NearlyEqual(axes.Zx, 0) || !Read.NearlyEqual(axes.Zy, 0) || !Read.NearlyEqual(axes.Zz, 1))
            throw new M2ModelException("UNSUPPORTED_MODEL", "block smoke requires the global XY frame");
        string[] ids = new string[] { request.XConstraintId, request.YConstraintId, request.WidthConstraintId, request.HeightConstraintId };
        HashSet<string> uniqueIds = new HashSet<string>(StringComparer.Ordinal);
        SketchDimensionalConstraint[] dimensions = new SketchDimensionalConstraint[4];
        V3ParameterBinding.Snapshot[] parameters = new V3ParameterBinding.Snapshot[5];
        for (int i = 0; i < 4; i++)
        {
            if (String.IsNullOrWhiteSpace(ids[i]) || !uniqueIds.Add(ids[i])) throw new M2ModelException("INVALID_REQUEST", "four distinct dimension IDs are required");
            dimensions[i] = V3FindDimension(sketch, ids[i]);
            parameters[i] = V3ParameterBinding.CaptureDimension(part, sketch, dimensions[i]);
        }
        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null || geometry.Length != 4) throw new M2ModelException("UNSUPPORTED_MODEL", "rectangle must have exactly four geometry objects");
        Line[] lines = new Line[4];
        for (int i = 0; i < 4; i++) { lines[i] = geometry[i] as Line; if (lines[i] == null) throw new M2ModelException("UNSUPPORTED_MODEL", "rectangle geometry must be lines"); }
        Line bottom = V3SpanLine(dimensions[2], "HorizontalDim");
        Line left = V3SpanLine(dimensions[3], "VerticalDim");
        bool hasBottom = false, hasLeft = false;
        foreach (Line line in lines) { if (line.Tag == bottom.Tag) hasBottom = true; if (line.Tag == left.Tag) hasLeft = true; }
        if (!hasBottom || !hasLeft || bottom.Tag == left.Tag)
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "span dimensions must reference rectangle geometry");
        V3CoordinateDimension(dimensions[0], originTag, bottom, "HorizontalDim");
        V3CoordinateDimension(dimensions[1], originTag, bottom, "VerticalDim");
        Point3d lower = bottom.StartPoint, right = bottom.EndPoint;
        double x = lower.X, y = lower.Y, width = right.X - x;
        double height = Math.Abs(left.StartPoint.Y - left.EndPoint.Y);
        if (x <= 0 || y <= 0 || width <= 0 || height <= 0 || !Read.NearlyEqual(lower.Z, 0) || !Read.NearlyEqual(right.Z, 0) || !Read.NearlyEqual(right.Y, y))
            throw new M2ModelException("UNSUPPORTED_MODEL", "rectangle must start at positive x/y and extend positively");
        if (!V3IsRectangle(lines, x, y, width, height)) throw new M2ModelException("UNSUPPORTED_MODEL", "sketch is not the required axis-aligned rectangle");
        if (!Read.NearlyEqual(parameters[0].Value, x) || !Read.NearlyEqual(parameters[1].Value, y) ||
            !Read.NearlyEqual(parameters[2].Value, width) || !Read.NearlyEqual(parameters[3].Value, height))
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "driving dimensions do not match measured rectangle");
        ExtrudeBuilder builder = null;
        try
        {
            builder = part.Features.CreateExtrudeBuilder(feature);
            if (builder == null || builder.Direction == null || builder.Limits == null || builder.Limits.StartExtend == null ||
                builder.Limits.EndExtend == null || builder.Limits.StartExtend.Value == null || builder.Limits.EndExtend.Value == null ||
                builder.Limits.StartExtend.TrimType != NXOpen.GeometricUtilities.Extend.ExtendType.Value ||
                builder.Limits.EndExtend.TrimType != NXOpen.GeometricUtilities.Extend.ExtendType.Value ||
                !Read.NearlyEqual(builder.Limits.StartExtend.Value.Value, 0) || builder.Direction.Vector.X != 0 ||
                builder.Direction.Vector.Y != 0 || !Read.NearlyEqual(builder.Direction.Vector.Z, 1) ||
                builder.BooleanOperation == null || builder.BooleanOperation.Type.ToString() != "Create" ||
                builder.Draft == null || builder.Draft.DraftOption.ToString() != "NoDraft" ||
                builder.Offset == null || builder.Offset.Option.ToString() != "NoOffset" ||
                builder.FeatureOptions == null || builder.FeatureOptions.BodyType.ToString() != "Solid")
                throw new M2ModelException("UNSUPPORTED_MODEL", "Extrude is not a positive undrafted finite solid create");
            V3RequireExtrudeSection(builder.Section, sketch, x, y, width, height);
            parameters[4] = V3ParameterBinding.CaptureExtrude(part, feature, builder.Limits.EndExtend.Value);
        }
        finally { if (builder != null) builder.Destroy(); }
        double depth = parameters[4].Value;
        if (depth <= 0) throw new M2ModelException("UNSUPPORTED_PARAMETER", "Extrude depth must be positive");
        HashSet<string> expressionNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (V3ParameterBinding.Snapshot parameter in parameters)
            if (!expressionNames.Add(parameter.Name)) throw new M2ModelException("UNSUPPORTED_PARAMETER", "five unique expressions are required");
        Map measure = (Map)((List<object>)inventory["bodies"])[0];
        if (measure["bbox_mm"] == null || measure["volume_mm3"] == null)
            throw new M2ModelException("MODEL_READ_FAILED", "block measurement unavailable");
        double[] box = ((List<object>)measure["bbox_mm"]).Cast<double>().ToArray();
        double volume = (double)measure["volume_mm3"];
        int bodyFaults; int[] bodyFaultTypes; Tag[] bodyFaultTags;
        UFSession.GetUFSession().Modl.AskBodyConsistency(body.Tag, out bodyFaults, out bodyFaultTypes, out bodyFaultTags);
        if (bodyFaults != 0) throw new M2ModelException("GEOMETRY_MISMATCH", "NX reports body consistency faults");
        double[] expectedBox = new double[] { x, y, 0, x + width, y + height, depth };
        for (int i = 0; i < 6; i++) if (!Read.NearlyEqual(box[i], expectedBox[i]))
            throw new M2ModelException("GEOMETRY_MISMATCH", "native body bounding box disagrees with block parameters");
        if (!Read.NearlyEqual(volume, width * height * depth))
            throw new M2ModelException("GEOMETRY_MISMATCH", "native body volume disagrees with block parameters");
        List<object> items = new List<object>();
        foreach (V3ParameterBinding.Snapshot p in parameters) items.Add(new Map {
            { "kind", p.Kind }, { "consumer_id", p.ConsumerId }, { "name", p.Name }, { "formula", p.Formula },
            { "unit", p.Unit }, { "value", p.Value }, { "geometry", Read.ObjectStrings(p.Geometry) },
            { "using_features", Read.ObjectStrings(p.UsingFeatures) }, { "referencing_expressions", Read.ObjectStrings(p.ReferencingExpressions) } });
        Map evidence = new Map {
            { "parameters", items }, { "sketch_id", request.SketchId }, { "extrude_id", request.ExtrudeFeatureId },
            { "body_id", request.BodyId }, { "bbox_mm", Read.NumberList(box) }, { "volume_mm3", volume },
            { "body_consistency_fault_count", bodyFaults } };
        return new V3BlockReading { Parameters = parameters, Values = new double[] { x, y, width, height, depth },
            Box = box, Volume = volume, Evidence = evidence };
    }

    private static SketchDimensionalConstraint V3FindDimension(Sketch sketch, string id)
    {
        SketchDimensionalConstraint found = null;
        int count = 0;
        foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
        {
            if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
            SketchConstraint[] items = sketch.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type);
            if (items == null) throw new M2ModelException("MODEL_READ_FAILED", "constraint inventory unavailable");
            foreach (SketchConstraint item in items) if (item != null && Read.RequiredJournalId(item, "constraint") == id) { found = item as SketchDimensionalConstraint; count++; }
        }
        if (count != 1 || found == null) throw new M2ModelException("UNSUPPORTED_PARAMETER", "dimension ID is missing or ambiguous");
        return found;
    }

    private static Line V3SpanLine(SketchDimensionalConstraint dimension, string type)
    {
        Sketch.DimensionGeometry[] operands = dimension.GetDimensionGeometry();
        if (dimension.ConstraintType.ToString() != type || operands == null || operands.Length != 2 || operands[0].Geometry == null ||
            operands[1].Geometry == null || operands[0].Geometry.Tag != operands[1].Geometry.Tag || !(operands[0].Geometry is Line) ||
            operands[0].AssocValue != 0 || operands[1].AssocValue != 0 ||
            !((operands[0].AssocType == Sketch.AssocType.StartPoint && operands[1].AssocType == Sketch.AssocType.EndPoint) ||
              (operands[1].AssocType == Sketch.AssocType.StartPoint && operands[0].AssocType == Sketch.AssocType.EndPoint)))
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "span dimension operands do not identify one line");
        return (Line)operands[0].Geometry;
    }
    private static void V3CoordinateDimension(SketchDimensionalConstraint dimension, Tag originTag, Line bottom, string type)
    {
        Sketch.DimensionGeometry[] operands = dimension.GetDimensionGeometry();
        if (dimension.ConstraintType.ToString() != type || operands == null || operands.Length != 2)
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "coordinate dimension has unexpected operands");
        bool point = false, line = false;
        foreach (Sketch.DimensionGeometry operand in operands)
        {
            if (operand.Geometry == null || operand.AssocValue != 0) continue;
            if (operand.Geometry.Tag == originTag &&
                (operand.AssocType == Sketch.AssocType.None || operand.AssocType == Sketch.AssocType.Midpoint)) point = true;
            if (operand.Geometry.Tag == bottom.Tag && operand.AssocType == Sketch.AssocType.StartPoint) line = true;
        }
        if (!point || !line) throw new M2ModelException("UNSUPPORTED_PARAMETER", "coordinate dimension does not use the rectangle origin and start point");
    }
    private static bool V3IsRectangle(Line[] lines, double x, double y, double w, double h)
    {
        bool[] sides = new bool[4];
        foreach (Line line in lines)
        {
            Point3d a = line.StartPoint, b = line.EndPoint;
            if (!Read.NearlyEqual(a.Z, 0) || !Read.NearlyEqual(b.Z, 0)) return false;
            bool horizontal = Read.NearlyEqual(a.Y, b.Y) && Read.NearlyEqual(Math.Min(a.X,b.X),x) && Read.NearlyEqual(Math.Max(a.X,b.X),x+w);
            bool vertical = Read.NearlyEqual(a.X, b.X) && Read.NearlyEqual(Math.Min(a.Y,b.Y),y) && Read.NearlyEqual(Math.Max(a.Y,b.Y),y+h);
            int side = horizontal && Read.NearlyEqual(a.Y,y) ? 0 : horizontal && Read.NearlyEqual(a.Y,y+h) ? 1 :
                vertical && Read.NearlyEqual(a.X,x) ? 2 : vertical && Read.NearlyEqual(a.X,x+w) ? 3 : -1;
            if (side < 0 || sides[side]) return false;
            sides[side] = true;
        }
        return sides[0] && sides[1] && sides[2] && sides[3];
    }
    private static void V3RequireExtrudeSection(Section section, Sketch sketch, double x, double y, double width, double height)
    {
        if (section == null) throw new M2ModelException("MODEL_READ_FAILED", "Extrude section unavailable");
        SectionData[] data;
        section.GetSectionData(out data);
        if (data == null || data.Length == 0) throw new M2ModelException("MODEL_READ_FAILED", "Extrude section rules unavailable");
        int ruleCount = 0;
        foreach (SectionData item in data)
        {
            if (item == null) throw new M2ModelException("MODEL_READ_FAILED", "null Extrude section data");
            SelectionIntentRule[] rules;
            item.GetRules(out rules);
            if (rules == null) throw new M2ModelException("MODEL_READ_FAILED", "Extrude section rules unavailable");
            foreach (SelectionIntentRule rule in rules)
            {
                CurveFeatureRule curveRule = rule as CurveFeatureRule;
                if (curveRule == null) throw new M2ModelException("UNSUPPORTED_MODEL", "Extrude section is not a whole-sketch rule");
                Feature[] inputs;
                curveRule.GetData(out inputs);
                if (inputs == null || inputs.Length != 1 || inputs[0] == null || inputs[0].Tag != sketch.Feature.Tag)
                    throw new M2ModelException("UNSUPPORTED_MODEL", "Extrude section references a different feature");
                ruleCount++;
            }
        }
        if (ruleCount != 1) throw new M2ModelException("UNSUPPORTED_MODEL", "Extrude section requires exactly one whole-sketch rule");
        NXObject[] output;
        section.GetOutputCurves(out output);
        if (output == null || output.Length != 4) throw new M2ModelException("UNSUPPORTED_MODEL", "Extrude section does not output four curves");
        Line[] lines = new Line[4];
        for (int i = 0; i < 4; i++) { lines[i] = output[i] as Line; if (lines[i] == null) throw new M2ModelException("UNSUPPORTED_MODEL", "Extrude section output is not linear"); }
        if (!V3IsRectangle(lines, x, y, width, height)) throw new M2ModelException("UNSUPPORTED_MODEL", "Extrude section output differs from rectangle");
    }
    private static void V3RequireFormulaState(V3BlockReading reading, bool bound)
    {
        string[] names = V3BlockNames();
        for (int i = 0; i < 5; i++)
        {
            V3ParameterBinding.Snapshot p = reading.Parameters[i];
            if (bound && p.Name != names[i]) throw new M2ModelException("UNSUPPORTED_PARAMETER", "expected bound expression name is absent");
            if (!(bound && i == 3) && !IsNumericRhsEqual(p.Formula, p.Value))
                throw new M2ModelException("UNSUPPORTED_PARAMETER", "independent block expressions must be numeric literals");
            if (bound && i == 3 && Regex.Replace(p.Formula, "\\s+", "") != "v3_width*2/3")
                throw new M2ModelException("UNSUPPORTED_PARAMETER", "height formula readback differs from the supported relation");
            int expectedReferences = bound && i == 2 ? 1 : 0;
            if (p.ReferencingExpressions.Count != expectedReferences ||
                (expectedReferences == 1 && p.ReferencingExpressions[0] != names[3]))
                throw new M2ModelException("UNSUPPORTED_PARAMETER", "unexpected native expression consumer");
        }
        if (bound && !Read.NearlyEqual(reading.Values[3], reading.Values[2] * 2.0 / 3.0))
            throw new M2ModelException("GEOMETRY_MISMATCH", "height does not follow width");
    }
    private static void V3RequireExpected(V3BlockReading before, V3BlockReading after, V3BlockBindingRequest request)
    {
        double[] expected = (double[])before.Values.Clone();
        if (request.Action == "edit_x") expected[0] = ParsePositiveMillimeters(request.ValueText, "value_text");
        if (request.Action == "edit_width") { expected[2] = ParsePositiveMillimeters(request.ValueText, "value_text"); expected[3] = expected[2] * 2.0 / 3.0; }
        for (int i = 0; i < 5; i++)
        {
            if (!Read.NearlyEqual(expected[i], after.Values[i]) || before.Parameters[i].Expression.Tag != after.Parameters[i].Expression.Tag ||
                before.Parameters[i].ConsumerId != after.Parameters[i].ConsumerId ||
                before.Parameters[i].Kind != after.Parameters[i].Kind || !Enumerable.SequenceEqual(before.Parameters[i].Geometry, after.Parameters[i].Geometry) ||
                !Enumerable.SequenceEqual(before.Parameters[i].UsingFeatures, after.Parameters[i].UsingFeatures))
                throw new M2ModelException("GEOMETRY_MISMATCH", "parameter value or native consumer changed unexpectedly");
        }
        if (request.Action == "bind" && (!before.Box.Zip(after.Box, Read.NearlyEqual).All(equal => equal) || !Read.NearlyEqual(before.Volume, after.Volume)))
            throw new M2ModelException("GEOMETRY_MISMATCH", "binding alone changed body geometry");
    }
    private static bool V3BlockEqual(V3BlockReading a, V3BlockReading b)
    {
        return a.Dirty == b.Dirty && a.Semantic == b.Semantic && Read.NearlyEqual(a.Volume, b.Volume) &&
            M2Json.CanonicalText(a.Evidence["parameters"]) == M2Json.CanonicalText(b.Evidence["parameters"]) &&
            a.Parameters.Zip(b.Parameters, (x, y) => x.Expression.Tag == y.Expression.Tag).All(equal => equal);
    }

    // Preserve all non-target expressions, feature relations and constraint
    // associations; target expression names are allowed to change during bind.
    private static string V3Preservation(Map snapshot, V3BlockReading reading)
    {
        HashSet<string> targetNames = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> targetConstraints = new HashSet<string>(StringComparer.Ordinal);
        foreach (V3ParameterBinding.Snapshot p in reading.Parameters)
        {
            targetNames.Add(p.Name);
            if (p.Kind == "driving_dimension") targetConstraints.Add(p.ConsumerId);
        }
        // Inventory is local to CaptureBlock and its semantic text has already been recorded.
        List<object> history = (List<object>)snapshot["features"];
        foreach (Map feature in history)
            ((List<object>)feature["expression_ids"]).RemoveAll(name => targetNames.Contains((string)name));
        Map sketch = (Map)((List<object>)snapshot["sketches"])[0];
        List<object> associations = (List<object>)sketch["constraints"];
        foreach (Map relation in associations)
        {
            if (!targetConstraints.Contains((string)relation["journal_id"])) continue;
            foreach (string field in new[] { "expression_name", "expression_rhs", "value", "expression_value", "computed_size", "semantic_key" })
                relation.Remove(field);
        }
        List<object> nonTarget = (List<object>)snapshot["expressions"];
        nonTarget.RemoveAll(item => targetNames.Contains((string)((Map)item)["name"]));
        return M2Json.CanonicalText(new Map { { "history", history }, { "associations", associations }, { "other_expressions", nonTarget } });
    }

#if UG11_NATIVE_TRIAL && !UG11_PARAMETER_TRIAL
    private static double ParsePositiveMillimeters(string text, string field)
    {
        double value;
        if (String.IsNullOrWhiteSpace(text) ||
            !Double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
            !Ug11P2ReadSupport.IsFinite(value) || value <= 0.0)
            throw new M2ModelException("INVALID_REQUEST", field + " must be a finite positive millimeter number");
        return value;
    }

    private static bool IsNumericRhsEqual(string rhs, double expected)
    {
        double parsed;
        return !String.IsNullOrWhiteSpace(rhs) &&
            Double.TryParse(rhs.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) &&
            Ug11P2ReadSupport.NearlyEqual(parsed, expected);
    }

#endif
}

namespace M2NxBridge
{
    internal static partial class Ug11SweepSupport
    {
        internal static Tag V3ReadDatumSupportedSketchAudited(Part work, Sketch sketch,
            DatumCsys internalDatum, DatumPlaneFeature externalFeature)
        {
            Plane result;
            SketchInPlaceBuilder builder = null;
            try
            {
                if (!F21InPart(work, internalDatum) || !F21InPart(work, externalFeature) ||
                    !F21InPart(work, sketch) || sketch.Feature == null || !F21InPart(work, sketch.Feature))
                    throw new M2ModelException("UNSUPPORTED_MODEL", "datum support is not native to the work part");
                DatumPlane externalPlane = externalFeature.DatumPlane;
                if (!F21InPart(work, externalPlane) || externalPlane.Feature == null || !externalPlane.Feature.Tag.Equals(externalFeature.Tag))
                    throw new M2ModelException("UNSUPPORTED_MODEL", "external datum plane identity is unavailable");
                builder = work.Sketches.CreateSketchInPlaceBuilder2(sketch);
                result = builder == null ? null : builder.PlaneReference;
                if (!F21InPart(work, result) || result.Method != PlaneTypes.MethodType.Coincident)
                    throw new M2ModelException("UNSUPPORTED_MODEL", "sketch PlaneReference is not a native Coincident plane");
                NXObject[] planeGeometry = result.GetGeometry();
                if (planeGeometry == null || planeGeometry.Length != 1 || planeGeometry[0] == null ||
                    !planeGeometry[0].Tag.Equals(externalPlane.Tag))
                    throw new M2ModelException("UNSUPPORTED_MODEL", "sketch support plane does not uniquely reference the external datum");
                UFSession uf = UFSession.GetUFSession();
                Tag csysTag, originTag; Tag[] axisTags, planeTags;
                uf.Modl.AskDatumCsysComponents(internalDatum.Tag, out csysTag, out originTag, out axisTags, out planeTags);
                if (axisTags == null || axisTags.Length != 3 || planeTags == null || planeTags.Length != 3)
                    throw new M2ModelException("UNSUPPORTED_MODEL", "internal datum components unavailable");
                Tag xformTag = uf.Modl.AskXformTagOfDatumCsys(internalDatum.Tag);
                NXObject csysObject = F21DatumObject(work, csysTag, "sketch coordinate system");
                F21DatumObject(work, xformTag, "sketch transform");
                NXObject attached = sketch.AttachPlane as NXObject;
                if (!F21InPart(work, attached) || !attached.Tag.Equals(planeTags[0]))
                    throw new M2ModelException("UNSUPPORTED_MODEL", "sketch attachment is not the internal datum XY plane");
                HashSet<string> components = new HashSet<string>(StringComparer.Ordinal);
                foreach (Tag tag in new Tag[] { csysTag, originTag, axisTags[0], axisTags[1], axisTags[2], planeTags[0], planeTags[1], planeTags[2] })
                {
                    NXObject obj = F21DatumObject(work, tag, "internal datum component");
                    if (!components.Add(obj.Tag.ToString())) throw new M2ModelException("UNSUPPORTED_MODEL", "duplicate datum component");
                }
                NXObject[] entities = internalDatum.GetEntities();
                HashSet<string> entityTags = new HashSet<string>(StringComparer.Ordinal);
                if (entities == null) throw new M2ModelException("UNSUPPORTED_MODEL", "datum entities unavailable");
                foreach (NXObject entity in entities)
                    if (!F21InPart(work, entity) || !entityTags.Add(entity.Tag.ToString()))
                        throw new M2ModelException("UNSUPPORTED_MODEL", "datum entity is ambiguous or external");
                Expression[] expressions = internalDatum.GetExpressions();
                if (!entityTags.SetEquals(components) || expressions == null || expressions.Length != 0 || !internalDatum.IsInternal)
                    throw new M2ModelException("UNSUPPORTED_MODEL", "internal datum definition is unsupported");
                // UG11 exposes associativity through the native Xform and DatumPlane smart-object graph.
                List<NXObject> sources = F21QueryDatumParents(work, xformTag, false);
                if (sources.Count != 2) throw new M2ModelException("UNSUPPORTED_MODEL", "datum transform source count is unsupported");
                NXOpen.Point point = null;
                DatumPlane sourceDatumPlane = null;
                foreach (NXObject source in sources)
                {
                    if (source is NXOpen.Point && point == null) point = (NXOpen.Point)source;
                    else if (source is DatumPlane && sourceDatumPlane == null) sourceDatumPlane = (DatumPlane)source;
                    else throw new M2ModelException("UNSUPPORTED_MODEL", "datum transform source types are ambiguous");
                }
                if (point == null || sourceDatumPlane == null || !sourceDatumPlane.Tag.Equals(externalPlane.Tag))
                    throw new M2ModelException("UNSUPPORTED_MODEL", "datum transform does not use the same native support plane");
                F21DatumLeaf(work, point);
                HashSet<string> graphNodes = new HashSet<string>(StringComparer.Ordinal);
                foreach (string node in new string[] { externalFeature.Tag.ToString(), externalPlane.Tag.ToString(),
                    internalDatum.Tag.ToString(), sketch.Feature.Tag.ToString(), csysObject.Tag.ToString(),
                    xformTag.ToString(), result.Tag.ToString(), point.Tag.ToString() })
                    if (!graphNodes.Add(node))
                        throw new M2ModelException("UNSUPPORTED_MODEL", "native datum support dependency graph has duplicate nodes");
                if (!V3TagsExact(V3FeatureTags(work, externalFeature.GetParents())) ||
                    !V3TagsExact(V3FeatureTags(work, externalFeature.GetChildren()), internalDatum.Tag.ToString()) ||
                    !V3TagsExact(V3FeatureTags(work, internalDatum.GetParents()), externalFeature.Tag.ToString()) ||
                    !V3TagsExact(V3FeatureTags(work, internalDatum.GetChildren()), sketch.Feature.Tag.ToString()) ||
                    !V3TagsExact(V3FeatureTags(work, sketch.Feature.GetParents()), internalDatum.Tag.ToString()) ||
                    !V3TagsExact(V3ObjectTags(F21QueryDatumParents(work, result.Tag, false)), externalPlane.Tag.ToString()) ||
                    !V3TagsExact(V3ObjectTags(F21QueryDatumParents(work, result.Tag, true)), externalPlane.Tag.ToString()) ||
                    !V3TagsExact(V3ObjectTags(F21QueryDatumParents(work, csysTag, false)), point.Tag.ToString(), externalPlane.Tag.ToString()) ||
                    !V3TagsExact(V3ObjectTags(F21QueryDatumParents(work, csysTag, true)), point.Tag.ToString(), externalPlane.Tag.ToString()) ||
                    !V3TagsExact(V3ObjectTags(F21QueryDatumParents(work, xformTag, true)), point.Tag.ToString(), externalPlane.Tag.ToString()))
                    throw new M2ModelException("UNSUPPORTED_MODEL", "native datum support dependency graph is ambiguous or incomplete");
                double[] origin = new double[3], x = new double[3], y = new double[3], z = new double[3]; double scale;
                uf.So.AskPointOfXform(xformTag, origin); uf.So.AskXDirectionOfXform(xformTag, x);
                uf.So.AskYDirectionOfXform(xformTag, y); uf.So.AskZDirectionOfXform(xformTag, z); uf.So.AskScaleOfXform(xformTag, out scale);
                F21DatumVector(origin, "datum origin"); F21DatumVector(x, "datum x"); F21DatumVector(y, "datum y"); F21DatumVector(z, "datum z");
                Matrix3x3 axes = sketch.Orientation.Element;
                if (!Read.IsFinite(scale) || Math.Abs(scale - 1) > 1e-9 || Math.Abs(F21Dot(x, x) - 1) > 1e-9 ||
                    Math.Abs(F21Dot(y, y) - 1) > 1e-9 || Math.Abs(F21Dot(z, z) - 1) > 1e-9 ||
                    Math.Abs(F21Dot(x, y)) > 1e-9 || F21Distance(F21Cross(x, y), z) > 1e-9 ||
                    F21Distance(origin, F21Point(point.Coordinates)) > F21Tol ||
                    F21Distance(origin, F21Point(sketch.Origin)) > F21Tol || F21Distance(origin, F21Point(result.Origin)) > F21Tol ||
                    F21Distance(z, F21Vector(result.Normal)) > 1e-9 ||
                    F21Distance(x, new double[] { axes.Xx, axes.Xy, axes.Xz }) > 1e-9 ||
                    F21Distance(y, new double[] { axes.Yx, axes.Yy, axes.Yz }) > 1e-9 ||
                    F21Distance(z, new double[] { axes.Zx, axes.Zy, axes.Zz }) > 1e-9)
                    throw new M2ModelException("UNSUPPORTED_MODEL", "support transform or sketch frame differs from native plane");
                // UG11 exposes the sketch origin through its attached datum CSYS.
                return originTag;
            }
            finally { if (builder != null) builder.Destroy(); }
        }

        private static bool V3TagsExact(string[] actual, params string[] expected)
        {
            if (actual == null || actual.Length != expected.Length) return false;
            HashSet<string> a = new HashSet<string>(actual, StringComparer.Ordinal);
            HashSet<string> e = new HashSet<string>(expected, StringComparer.Ordinal);
            return a.Count == actual.Length && e.Count == expected.Length && a.SetEquals(e);
        }

        private static string[] V3FeatureTags(Part work, Feature[] features)
        {
            if (features == null) throw new M2ModelException("UNSUPPORTED_MODEL", "feature dependency inventory unavailable");
            List<string> tags = new List<string>();
            foreach (Feature feature in features)
            {
                if (!F21InPart(work, feature)) throw new M2ModelException("UNSUPPORTED_MODEL", "feature dependency is missing or external");
                tags.Add(feature.Tag.ToString());
            }
            return tags.ToArray();
        }

        private static string[] V3ObjectTags(List<NXObject> objects)
        {
            if (objects == null) throw new M2ModelException("UNSUPPORTED_MODEL", "smart object dependency inventory unavailable");
            List<string> tags = new List<string>();
            foreach (NXObject item in objects)
            {
                if (item == null) throw new M2ModelException("UNSUPPORTED_MODEL", "smart object dependency is null");
                tags.Add(item.Tag.ToString());
            }
            return tags.ToArray();
        }
    }
}
#endif
