using System;
using System.Collections.Generic;
using NXOpen;
using NXOpen.Features;
using NxSketchMcp.M2;

public sealed class Ug11BooleanBuilderCleanupException : Exception
{
    public Ug11BooleanBuilderCleanupException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>NX 11 native Boolean feature factory and clean-part readback.</summary>
public static class Ug11BooleanFactory
{
    private sealed class BooleanBuilderReadback
    {
        internal string Operation;
        internal string NativeOperation;
        internal bool RetainTools;
        internal bool RetainTarget;
        internal bool CopyTargets;
        internal bool CopyTools;
        internal string[] TargetBodyIds;
        internal string[] TargetBodyTags;
        internal string[] ToolBodyIds;
        internal string[] ToolBodyTags;
    }

    public static Feature CreateForUg11(Part part, string operation, Body target, Body[] tools, bool retainTools)
    {
        return CreateForUg11(part, operation, target, tools, retainTools, null);
    }

    public static Feature CreateForUg11(Part part, string operation, Body target, Body[] tools,
        bool retainTools, double? distanceToleranceMm)
    {
        if (part == null) throw new ArgumentNullException("part");
        Feature.BooleanType nativeOperation = ParseOperation(operation);
        CheckBody(part, target, "target");
        if (tools == null || tools.Length == 0 || tools.Length > 32)
            throw new ArgumentException("Between 1 and 32 tool bodies are required.", "tools");
        if (distanceToleranceMm.HasValue &&
            (Double.IsNaN(distanceToleranceMm.Value) || Double.IsInfinity(distanceToleranceMm.Value) ||
             distanceToleranceMm.Value <= 0.0))
            throw new ArgumentOutOfRangeException("distanceToleranceMm", "Boolean tolerance must be finite and positive.");

        HashSet<Tag> inputTags = new HashSet<Tag>();
        inputTags.Add(target.Tag);
        foreach (Body tool in tools)
        {
            CheckBody(part, tool, "tools");
            if (!inputTags.Add(tool.Tag))
                throw new ArgumentException("Target and tool bodies must be distinct solid bodies.", "tools");
        }

        string[] expectedTargetTags = Tags(new Body[] { target });
        string[] expectedToolTags = Tags(tools);

        BooleanBuilder builder = null;
        Feature feature;
        try
        {
            builder = part.Features.CreateBooleanBuilderUsingCollector(null);
            if (builder == null)
                throw new InvalidOperationException("NX did not create a Boolean builder.");
            builder.Operation = nativeOperation;
            builder.RetainTarget = false;
            builder.RetainTool = retainTools;
            builder.ConvertToSew = false;
            if (distanceToleranceMm.HasValue)
                builder.Tolerance = distanceToleranceMm.Value;

            if (builder.Targets == null || !builder.Targets.Add(target))
                throw new InvalidOperationException("NX did not accept the Boolean target body.");

            ScCollector toolCollector = part.ScCollectors.CreateCollector();
            if (toolCollector == null)
                throw new InvalidOperationException("NX did not create the Boolean tool collector.");
            BodyDumbRule toolRule = part.ScRuleFactory.CreateRuleBodyDumb(tools);
            if (toolRule == null)
                throw new InvalidOperationException("NX did not create the Boolean tool body rule.");
            toolCollector.ReplaceRules(new SelectionIntentRule[] { toolRule }, false);
            builder.ToolBodyCollector = toolCollector;

            if (!builder.Validate())
                throw new InvalidOperationException("NX rejected the Boolean definition.");
            feature = builder.CommitFeature();
            if (!(feature is BooleanFeature))
                throw new InvalidOperationException("NX did not return a native BooleanFeature.");
        }
        finally
        {
            if (builder != null) Destroy(builder);
        }

        Body[] committedOutputs = ReadOutputBodies(part, (BooleanFeature)feature, false);
        string[] expectedOutputTags = Tags(committedOutputs);

        Dictionary<string, object> read = Read(part, feature, true, false, distanceToleranceMm, "M3_ANALYSIS_STATE_UNKNOWN");
        string[] actualTargetTags = read["target_body_tags"] as string[];
        string[] actualToolTags = read["tool_body_tags"] as string[];
        string[] actualOutputTags = read["output_body_tags"] as string[];
        if (!String.Equals(read["operation"] as string, operation, StringComparison.Ordinal) ||
            !(read["retain_tools"] is bool) || (bool)read["retain_tools"] != retainTools ||
            !SameTags(actualTargetTags, expectedTargetTags) ||
            !SameTags(actualToolTags, expectedToolTags) ||
            !SameTags(actualOutputTags, expectedOutputTags))
        {
            throw new InvalidOperationException(
                "Native Boolean associations or retain policy do not match the request: operation=" +
                operation + "/" + read["operation"] +
                ", retain=" + retainTools + "/" + read["retain_tools"] +
                ", target_tags=" + String.Join(",", expectedTargetTags) + "/" +
                (actualTargetTags == null ? "null" : String.Join(",", actualTargetTags)) +
                ", tool_tags=" + String.Join(",", expectedToolTags) + "/" +
                (actualToolTags == null ? "null" : String.Join(",", actualToolTags)) +
                ", output_tags=" + String.Join(",", expectedOutputTags) + "/" +
                (actualOutputTags == null ? "null" : String.Join(",", actualOutputTags)) + ".");
        }
        return feature;
    }

    public static Dictionary<string, object> Read(Part part, Feature feature, bool requireCollector)
    {
        return Read(part, feature, requireCollector, false, null, "M3_ANALYSIS_STATE_UNKNOWN");
    }

    internal static Dictionary<string, object> Read(Part part, Feature feature, bool requireCollector,
        string cleanupErrorCode)
    {
        return Read(part, feature, requireCollector, false, null, cleanupErrorCode);
    }

    internal static Dictionary<string, object> Read(Part part, Feature feature, bool requireCollector,
        bool allowEmptyOutputs, double? expectedToleranceMm, string cleanupErrorCode)
    {
        if (part == null) throw new ArgumentNullException("part");
        BooleanFeature booleanFeature = feature as BooleanFeature;
        if (booleanFeature == null || booleanFeature.IsOccurrence ||
            booleanFeature.OwningPart == null || !booleanFeature.OwningPart.Tag.Equals(part.Tag))
            throw new ArgumentException("A native BooleanFeature in the supplied part is required.", "feature");

        string featureId = Id(booleanFeature);
        string featureTag = booleanFeature.Tag.ToString();
        Body[] outputs = ReadOutputBodies(part, booleanFeature, allowEmptyOutputs);
        string[] outputIds = Ids(outputs);
        string[] outputTags = Tags(outputs);

        BooleanBuilderReadback rb = Ug11P2ReadSupport.ReadWithUndoMark(part, cleanupErrorCode, delegate
        {
            BooleanBuilder builder = null;
            try
            {
                builder = part.Features.CreateBooleanBuilder(booleanFeature);
                if (builder == null)
                    throw new InvalidOperationException("NX did not reopen the Boolean feature.");
                if (expectedToleranceMm.HasValue && !(Math.Abs(builder.Tolerance - expectedToleranceMm.Value) <= 1e-12))
                    throw new InvalidOperationException("Committed Boolean did not retain the requested distance tolerance.");

                string operation = OperationName(builder.Operation);
                if (builder.RetainTarget || builder.CopyTargets ||
                    builder.CopyTools != builder.RetainTool || builder.ConvertToSew)
                    throw new InvalidOperationException(
                        "Unsupported or inconsistent native Boolean target, retain, or sew policy.");

                if (builder.Targets == null)
                    throw new InvalidOperationException("Missing native Boolean target list.");
                Body[] targets = builder.Targets.GetArray();
                if (targets == null || targets.Length != 1)
                    throw new InvalidOperationException("Expected exactly one Boolean target body.");
                CheckBody(part, targets[0], "target");

                Body[] tools;
                if (builder.ToolBodyCollector != null)
                {
                    tools = CollectorBodies(part, builder.ToolBodyCollector, "tool");
                }
                else if (!requireCollector)
                {
                    if (builder.Tools == null)
                        throw new InvalidOperationException("Missing native Boolean tool list.");
                    DisplayableObject[] rawTools = builder.Tools.GetArray();
                    if (rawTools == null || rawTools.Length == 0)
                        throw new InvalidOperationException("Cannot read native Boolean tool bodies.");
                    tools = new Body[rawTools.Length];
                    for (int i = 0; i < rawTools.Length; i++)
                    {
                        tools[i] = rawTools[i] as Body;
                        CheckBody(part, tools[i], "tool");
                    }
                }
                else
                {
                    throw new InvalidOperationException("Missing native Boolean tool collector.");
                }

                if (tools.Length == 0)
                    throw new InvalidOperationException("Expected at least one Boolean tool body.");

                HashSet<Tag> inputs = new HashSet<Tag>();
                inputs.Add(targets[0].Tag);
                foreach (Body body in tools)
                {
                    if (!inputs.Add(body.Tag))
                        throw new InvalidOperationException("Boolean input bodies are not distinct.");
                }

                return new BooleanBuilderReadback
                {
                    Operation = operation,
                    NativeOperation = builder.Operation.ToString(),
                    RetainTools = builder.RetainTool,
                    RetainTarget = builder.RetainTarget,
                    CopyTargets = builder.CopyTargets,
                    CopyTools = builder.CopyTools,
                    TargetBodyIds = Ids(targets),
                    TargetBodyTags = Tags(targets),
                    ToolBodyIds = Ids(tools),
                    ToolBodyTags = Tags(tools)
                };
            }
            finally
            {
                if (builder != null) Destroy(builder);
            }
        });

        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "feature_id", featureId },
            { "feature_tag", featureTag },
            { "operation", rb.Operation },
            { "native_operation", rb.NativeOperation },
            { "retain_tools", rb.RetainTools },
            { "retain_target", rb.RetainTarget },
            { "copy_targets", rb.CopyTargets },
            { "copy_tools", rb.CopyTools },
            { "target_body_ids", rb.TargetBodyIds },
            { "target_body_tags", rb.TargetBodyTags },
            { "tool_body_ids", rb.ToolBodyIds },
            { "tool_body_tags", rb.ToolBodyTags },
            { "output_body_ids", outputIds },
            { "output_body_tags", outputTags }
        };
    }

    public static Dictionary<string, object> ToTagIndependentDefinition(Dictionary<string, object> raw)
    {
        if (raw == null) throw new ArgumentNullException("raw");
        Dictionary<string, object> stable = new Dictionary<string, object>(StringComparer.Ordinal);
        string[] scalarKeys = new string[]
        {
            "feature_id", "operation", "native_operation",
            "retain_tools", "retain_target", "copy_targets", "copy_tools"
        };
        foreach (string key in scalarKeys)
        {
            if (raw.ContainsKey(key))
                stable.Add(key, raw[key]);
        }
        stable.Add("target_body_ids", SortedStringCopy(raw.ContainsKey("target_body_ids") ? raw["target_body_ids"] as string[] : null));
        stable.Add("tool_body_ids", SortedStringCopy(raw.ContainsKey("tool_body_ids") ? raw["tool_body_ids"] as string[] : null));
        stable.Add("output_body_ids", SortedStringCopy(raw.ContainsKey("output_body_ids") ? raw["output_body_ids"] as string[] : null));
        return stable;
    }

    internal static Dictionary<string, object> ReadTagIndependent(Part part, Feature feature,
        bool requireCollector, bool allowEmptyOutputs, string cleanupErrorCode)
    {
        Dictionary<string, object> raw = Read(part, feature, requireCollector, allowEmptyOutputs, null, cleanupErrorCode);
        return ToTagIndependentDefinition(raw);
    }

    private static Body[] ReadOutputBodies(Part part, BooleanFeature booleanFeature, bool allowEmptyOutputs)
    {
        Body[] outputs = booleanFeature.GetBodies();
        if (outputs == null)
            throw new InvalidOperationException("NX returned a null Boolean output body list.");
        if (!allowEmptyOutputs && outputs.Length == 0)
            throw new InvalidOperationException("NX returned no Boolean output bodies.");
        HashSet<Tag> outputTags = new HashSet<Tag>();
        foreach (Body body in outputs)
        {
            CheckBody(part, body, "output");
            if (!outputTags.Add(body.Tag))
                throw new InvalidOperationException("NX returned duplicate Boolean output bodies.");
        }
        return outputs;
    }

    private static Feature.BooleanType ParseOperation(string operation)
    {
        if (operation == "unite") return Feature.BooleanType.Unite;
        if (operation == "subtract") return Feature.BooleanType.Subtract;
        if (operation == "intersect") return Feature.BooleanType.Intersect;
        throw new ArgumentException("Operation must be unite, subtract, or intersect.", "operation");
    }

    private static string OperationName(Feature.BooleanType operation)
    {
        if (operation == Feature.BooleanType.Unite) return "unite";
        if (operation == Feature.BooleanType.Subtract) return "subtract";
        if (operation == Feature.BooleanType.Intersect) return "intersect";
        throw new InvalidOperationException("Unsupported native Boolean operation.");
    }

    private static void CheckBody(Part part, Body body, string label)
    {
        if (body == null || body.IsOccurrence || body.OwningPart == null ||
            !body.OwningPart.Tag.Equals(part.Tag) || !body.IsSolidBody)
            throw new ArgumentException("A solid " + label + " body in the supplied part is required.", label);
    }

    private static Body[] CollectorBodies(Part part, ScCollector collector, string label)
    {
        if (collector == null)
            throw new InvalidOperationException("Missing native Boolean " + label + " collector.");
        TaggedObject[] objects = collector.GetObjects();
        if (objects == null)
            throw new InvalidOperationException("Cannot read native Boolean " + label + " collector.");
        Body[] bodies = new Body[objects.Length];
        for (int i = 0; i < objects.Length; i++)
        {
            bodies[i] = objects[i] as Body;
            CheckBody(part, bodies[i], label);
        }
        return bodies;
    }

    private static string Id(NXObject obj)
    {
        string id = obj == null ? null : obj.JournalIdentifier;
        if (String.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException("NX object has no journal identifier.");
        return id;
    }

    private static string[] Ids(Body[] bodies)
    {
        string[] ids = new string[bodies.Length];
        for (int i = 0; i < bodies.Length; i++) ids[i] = Id(bodies[i]);
        return ids;
    }

    private static string[] Tags(Body[] bodies)
    {
        string[] tags = new string[bodies.Length];
        for (int i = 0; i < bodies.Length; i++) tags[i] = bodies[i].Tag.ToString();
        return tags;
    }

    private static string[] SortedStringCopy(string[] source)
    {
        if (source == null) return new string[0];
        string[] copy = (string[])source.Clone();
        Array.Sort(copy, StringComparer.Ordinal);
        return copy;
    }

    private static bool SameTags(string[] observed, string[] expected)
    {
        if (observed == null || expected == null || observed.Length != expected.Length) return false;
        HashSet<string> tags = new HashSet<string>(observed, StringComparer.Ordinal);
        if (tags.Count != expected.Length) return false;
        foreach (string tag in expected)
            if (!tags.Remove(tag)) return false;
        return tags.Count == 0;
    }

    private static void Destroy(BooleanBuilder builder)
    {
        try { builder.Destroy(); }
        catch (Exception error)
        {
            throw new Ug11BooleanBuilderCleanupException(
                "NX Boolean builder destruction failed; model state is unknown.", error);
        }
    }
}
