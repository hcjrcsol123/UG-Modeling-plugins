#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.GeometricUtilities;
using NXOpen.UF;
using NxSketchMcp.M2;
using ReadSupport = Ug11P2ReadSupport;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace M2NxBridge
{
    public sealed class Ug11FeaturePatternBuilderCleanupException : Exception
    {
        public Ug11FeaturePatternBuilderCleanupException(string message, Exception inner) : base(message, inner) { }
    }

    public sealed class Ug11FeaturePatternDefinition
    {
        public string FeatureTag, FeatureId, SeedFeatureTag, SeedFeatureId;
        public string Method, OutputOption, ExpressionOption, PatternType, Orientation, Stagger;
        public bool SeedOnly, FrameOnly, ReferenceInferred;
        public string ReferencePointTag;
        public double[] ReferencePointMm;

        public bool UseY, XFlip, XSymmetry, YFlip, YSymmetry;
        public string XSpaceType, YSpaceType, XDirectionTag, YDirectionTag;
        public double XCount, XPitch, YCount, YPitch;
        public string XCountRhs, XPitchRhs, YCountRhs, YPitchRhs;
        public Map XCountExpression, XPitchExpression, YCountExpression, YPitchExpression;
        public double[] XDirection, YDirection;

        public double Count, Angle;
        public string CountRhs, AngleRhs, SpaceType, PitchOption;
        public Map CountExpression, AngleExpression;
        public double[] AxisOrigin, AxisDirection;
        public string AxisTag, AxisPointTag, AxisDirectionTag;
        public bool IncludeSeed, Flip, UseRadial;

        public List<Map> Instances;

        public Map ToMap()
        {
            List<object> instanceList = new List<object>();
            if (Instances != null)
            {
                foreach (Map item in Instances)
                    instanceList.Add(new Map(item, StringComparer.Ordinal));
            }
            Map map = new Map(StringComparer.Ordinal)
            {
                { "feature_id", FeatureId },
                { "seed_feature_id", SeedFeatureId },
                { "method", Method },
                { "output_option", OutputOption },
                { "expression_option", ExpressionOption },
                { "pattern_type", PatternType },
                { "seed_only", SeedOnly },
                { "frame_only", FrameOnly },
                { "reference_point_tag", ReferencePointTag },
                { "reference_point_mm", ReferencePointMm == null ? null : (double[])ReferencePointMm.Clone() },
                { "reference_inferred", ReferenceInferred },
                { "stagger", Stagger },
                { "instances", instanceList }
            };
            if (PatternType == "Linear")
            {
                map.Add("use_y", UseY);
                map.Add("orientation", Orientation);
                map.Add("x_count", XCount);
                map.Add("x_count_rhs", XCountRhs);
                map.Add("x_pitch", XPitch);
                map.Add("x_pitch_rhs", XPitchRhs);
                map.Add("x_count_expression", CloneExpr(XCountExpression));
                map.Add("x_pitch_expression", CloneExpr(XPitchExpression));
                map.Add("x_space_type", XSpaceType);
                map.Add("x_flip", XFlip);
                map.Add("x_symmetry", XSymmetry);
                map.Add("x_direction", XDirection == null ? null : (double[])XDirection.Clone());
                map.Add("x_direction_tag", XDirectionTag);
                if (UseY)
                {
                    map.Add("y_count", YCount);
                    map.Add("y_count_rhs", YCountRhs);
                    map.Add("y_pitch", YPitch);
                    map.Add("y_pitch_rhs", YPitchRhs);
                    map.Add("y_count_expression", CloneExpr(YCountExpression));
                    map.Add("y_pitch_expression", CloneExpr(YPitchExpression));
                    map.Add("y_space_type", YSpaceType);
                    map.Add("y_flip", YFlip);
                    map.Add("y_symmetry", YSymmetry);
                    map.Add("y_direction", YDirection == null ? null : (double[])YDirection.Clone());
                    map.Add("y_direction_tag", YDirectionTag);
                }
            }
            else if (PatternType == "Circular")
            {
                map.Add("count", Count);
                map.Add("count_rhs", CountRhs);
                map.Add("angle", Angle);
                map.Add("angle_rhs", AngleRhs);
                map.Add("count_expression", CloneExpr(CountExpression));
                map.Add("angle_expression", CloneExpr(AngleExpression));
                map.Add("orientation", Orientation);
                map.Add("space_type", SpaceType);
                map.Add("pitch_option", PitchOption);
                map.Add("axis_origin", AxisOrigin == null ? null : (double[])AxisOrigin.Clone());
                map.Add("axis_direction", AxisDirection == null ? null : (double[])AxisDirection.Clone());
                map.Add("axis_tag", AxisTag);
                map.Add("axis_point_tag", AxisPointTag);
                map.Add("axis_direction_tag", AxisDirectionTag);
                map.Add("include_seed", IncludeSeed);
                map.Add("flip", Flip);
                map.Add("use_radial", UseRadial);
            }
            return map;
        }

        public Map ToTagIndependentMap()
        {
            Map map = ToMap();
            foreach (string key in new string[] {
                "reference_point_tag", "x_direction_tag", "y_direction_tag",
                "axis_tag", "axis_point_tag", "axis_direction_tag"
            })
            {
                map.Remove(key);
            }
            List<object> rawInstances = map["instances"] as List<object>;
            List<object> cleanInstances = new List<object>();
            if (rawInstances != null)
            {
                foreach (object obj in rawInstances)
                {
                    Map row = obj as Map;
                    if (row == null) continue;
                    Map copy = new Map(row, StringComparer.Ordinal);
                    copy.Remove("instance_tag");
                    copy.Remove("output_feature_tag");
                    copy.Remove("body_tag");
                    cleanInstances.Add(copy);
                }
                cleanInstances.Sort(delegate(object a, object b)
                {
                    return String.CompareOrdinal((string)((Map)a)["instance_id"], (string)((Map)b)["instance_id"]);
                });
            }
            map["instances"] = cleanInstances;
            return map;
        }

        public HashSet<string> HelperTags()
        {
            var tags = new HashSet<string>(StringComparer.Ordinal);
            foreach (string tag in new string[] {
                ReferencePointTag, XDirectionTag, YDirectionTag, AxisTag, AxisPointTag, AxisDirectionTag
            })
            {
                if (!String.IsNullOrEmpty(tag)) tags.Add(tag);
            }
            return tags;
        }

        private static Map CloneExpr(Map expr)
        {
            return expr == null ? null : new Map(expr, StringComparer.Ordinal);
        }
    }

    public sealed class Ug11TagIndependentPatternDefinition
    {
        private readonly Map values;
        private readonly List<string> outputBodyIds;

        internal Ug11TagIndependentPatternDefinition(Ug11FeaturePatternDefinition definition,
            string seedBodyId, double[] seedBounds, SortedDictionary<string, double[]> instanceBoundsById)
            : this(definition, seedBodyId, null, seedBounds, instanceBoundsById)
        {
        }

        internal Ug11TagIndependentPatternDefinition(Ug11FeaturePatternDefinition definition,
            string seedBodyId, IEnumerable<string> seedBodyIds, double[] seedBounds,
            SortedDictionary<string, double[]> instanceBoundsById)
        {
            values = definition.ToTagIndependentMap();
            values.Add("seed_body_id", seedBodyId);
            values.Add("seed_bounds_mm", seedBounds == null ? null : (double[])seedBounds.Clone());
            Map boundsMap = new Map(StringComparer.Ordinal);
            if (instanceBoundsById != null)
            {
                foreach (KeyValuePair<string, double[]> entry in instanceBoundsById)
                    boundsMap.Add(entry.Key, entry.Value == null ? null : (double[])entry.Value.Clone());
            }
            values.Add("instance_bounds_mm", boundsMap);

            HashSet<string> excludedSeedBodyIds = new HashSet<string>(StringComparer.Ordinal);
            if (!String.IsNullOrEmpty(seedBodyId))
                excludedSeedBodyIds.Add(seedBodyId);
            if (seedBodyIds != null)
            {
                foreach (string id in seedBodyIds)
                {
                    if (!String.IsNullOrEmpty(id))
                        excludedSeedBodyIds.Add(id);
                }
            }

            outputBodyIds = new List<string>();
            Dictionary<string, int> bodyIdCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            List<object> instances = values["instances"] as List<object>;
            if (instances != null)
            {
                foreach (object obj in instances)
                {
                    Map row = obj as Map;
                    if (row == null || !row.ContainsKey("body_id")) continue;
                    string bodyId = row["body_id"] as string;
                    if (String.IsNullOrEmpty(bodyId)) continue;
                    int count;
                    bodyIdCounts.TryGetValue(bodyId, out count);
                    bodyIdCounts[bodyId] = count + 1;
                }
                foreach (object obj in instances)
                {
                    Map row = obj as Map;
                    if (row == null || !row.ContainsKey("body_id")) continue;
                    string bodyId = row["body_id"] as string;
                    if (String.IsNullOrEmpty(bodyId)) continue;
                    if (excludedSeedBodyIds.Contains(bodyId))
                        continue;
                    if (bodyIdCounts[bodyId] != 1)
                        continue;
                    outputBodyIds.Add(bodyId);
                }
            }
        }

        public Map ToMap()
        {
            Map copy = new Map(values, StringComparer.Ordinal);
            if (values.ContainsKey("seed_bounds_mm") && values["seed_bounds_mm"] is double[])
                copy["seed_bounds_mm"] = ((double[])values["seed_bounds_mm"]).Clone();
            if (values.ContainsKey("reference_point_mm") && values["reference_point_mm"] is double[])
                copy["reference_point_mm"] = ((double[])values["reference_point_mm"]).Clone();
            foreach (string vecKey in new string[] { "x_direction", "y_direction", "axis_origin", "axis_direction" })
            {
                if (values.ContainsKey(vecKey) && values[vecKey] is double[])
                    copy[vecKey] = ((double[])values[vecKey]).Clone();
            }
            Map bounds = values["instance_bounds_mm"] as Map;
            if (bounds != null)
            {
                Map boundsCopy = new Map(StringComparer.Ordinal);
                foreach (KeyValuePair<string, object> entry in bounds)
                    boundsCopy.Add(entry.Key, entry.Value is double[] ? ((double[])entry.Value).Clone() : entry.Value);
                copy["instance_bounds_mm"] = boundsCopy;
            }
            List<object> instList = values["instances"] as List<object>;
            if (instList != null)
            {
                List<object> instCopy = new List<object>(instList.Count);
                foreach (object obj in instList)
                {
                    Map row = obj as Map;
                    instCopy.Add(row == null ? null : new Map(row, StringComparer.Ordinal));
                }
                copy["instances"] = instCopy;
            }
            return copy;
        }

        public List<string> OutputBodyIds()
        {
            return new List<string>(outputBodyIds);
        }
    }

    public static class Ug11FeaturePatternFactory
    {
        private const string Unknown = "M3_ANALYSIS_STATE_UNKNOWN";

        internal static bool InPart(Part part, NXObject item)
        {
            return part != null && item != null && !item.IsOccurrence &&
                item.OwningPart != null && item.OwningPart.Tag.Equals(part.Tag);
        }

        private static void Destroy(Builder builder)
        {
            try { builder.Destroy(); }
            catch (Exception ex)
            {
                throw new Ug11FeaturePatternBuilderCleanupException("UG11 pattern builder destruction failed.", ex);
            }
        }

        private static T Isolated<T>(Part part, Func<T> read)
        {
            return ReadSupport.ReadWithUndoMark<T>(part, Unknown, delegate
            {
                try { return read(); }
                catch (Ug11FeaturePatternBuilderCleanupException ex)
                {
                    throw new M2ModelException(Unknown, ex.Message, new Map {
                        { "exception_type", ex.InnerException.GetType().Name },
                        { "exception_message", ex.InnerException.Message }
                    });
                }
            });
        }

        public static bool ReadSeedCreateMode(Session session, UFSession uf, Part part, Feature seed)
        {
            if (!InPart(part, seed) || (!(seed is Block) && !(seed is Extrude))) return false;
            return Isolated(part, delegate
            {
                if (seed is Block)
                {
                    BlockFeatureBuilder block = part.Features.CreateBlockFeatureBuilder((Block)seed);
                    try { return block.BooleanType.ToString() == "Create"; }
                    finally { Destroy(block); }
                }
                ExtrudeBuilder extrude = part.Features.CreateExtrudeBuilder((Extrude)seed);
                try { return extrude.BooleanOperation.Type == BooleanOperation.BooleanType.Create; }
                finally { Destroy(extrude); }
            });
        }

        private static string Formula(double value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private static Point3d ToPoint(double[] a)
        {
            return new Point3d(a[0], a[1], a[2]);
        }

        private static Vector3d ToVector(double[] a)
        {
            return new Vector3d(a[0], a[1], a[2]);
        }

        private static double[] Components(Vector3d v)
        {
            return new double[] { ReadSupport.CleanZero(v.X), ReadSupport.CleanZero(v.Y), ReadSupport.CleanZero(v.Z) };
        }

        private static double[] Components(Point3d p)
        {
            return new double[] { ReadSupport.CleanZero(p.X), ReadSupport.CleanZero(p.Y), ReadSupport.CleanZero(p.Z) };
        }

        private static Map ExpressionData(Expression expression)
        {
            if (expression == null)
                throw new InvalidOperationException("Native pattern expression is missing.");
            return new Map(StringComparer.Ordinal)
            {
                { "rhs", expression.RightHandSide },
                { "value", ReadSupport.CleanZero(expression.Value) },
                { "units", expression.Units == null ? null : expression.Units.JournalIdentifier }
            };
        }

        internal static bool HasParent(Feature feature, Feature expected)
        {
            Feature[] parents = feature == null ? null : feature.GetParents();
            if (parents == null || expected == null) return false;
            foreach (Feature parent in parents)
                if (parent != null && parent.Tag.Equals(expected.Tag)) return true;
            return false;
        }

        // The caller owns the outer undo mark and UpdateManager.DoUpdate.
        public static PatternFeature Create(Part part, Feature seed, M3FeaturePatternRequest d)
        {
            if (part == null || part.PartUnits != BasePart.Units.Millimeters || !InPart(part, seed) || d == null)
                throw new ArgumentException("Pattern requires a native seed in the millimeter work part.");

            PatternFeatureBuilder b = part.Features.CreatePatternFeatureBuilder(null);
            if (b == null) throw new InvalidOperationException("NX did not create PatternFeatureBuilder.");
            try
            {
                if (!b.FeatureList.Add(new Feature[] { seed }))
                    throw new InvalidOperationException("NX rejected the seed feature.");
                b.PatternMethod = PatternFeatureBuilder.PatternMethodOptions.Simple;
                b.OutputOption = PatternFeatureBuilder.OutputOptions.PatternFeature;
                b.ExpressionOption = PatternFeatureBuilder.ExpressionTransferOptions.CreateNew;

                if (d.Mode == "linear" || d.Mode == "rectangular")
                {
                    b.PatternService.PatternType = PatternDefinition.PatternEnum.Linear;
                    b.PatternService.PatternOrientation.LinearOrientationOption = PatternOrientation.Enum.Fixed;
                    RectangularPattern r = b.PatternService.RectangularDefinition;
                    r.UseYDirectionToggle = d.Mode == "rectangular";
                    r.XSpacing.NCopies.RightHandSide = d.Count1.ToString(CultureInfo.InvariantCulture);
                    r.XSpacing.PitchDistance.RightHandSide = Formula(d.Pitch1Mm);
                    r.XDirection = part.Directions.CreateDirection(
                        new Point3d(0, 0, 0), ToVector(d.Direction1), SmartObject.UpdateOption.WithinModeling);
                    if (r.UseYDirectionToggle)
                    {
                        r.YSpacing.NCopies.RightHandSide = d.Count2.ToString(CultureInfo.InvariantCulture);
                        r.YSpacing.PitchDistance.RightHandSide = Formula(d.Pitch2Mm);
                        r.YDirection = part.Directions.CreateDirection(
                            new Point3d(0, 0, 0), ToVector(d.Direction2), SmartObject.UpdateOption.WithinModeling);
                    }
                }
                else if (d.Mode == "circular")
                {
                    b.PatternService.PatternType = PatternDefinition.PatternEnum.Circular;
                    b.PatternService.PatternOrientation.CircularOrientationOption = PatternOrientation.Enum.FollowPattern;
                    CircularPattern c = b.PatternService.CircularDefinition;
                    c.AngularSpacing.NCopies.RightHandSide = d.Count1.ToString(CultureInfo.InvariantCulture);
                    c.AngularSpacing.PitchAngle.RightHandSide = Formula(d.AngleDeg);
                    Point p = part.Points.CreatePoint(ToPoint(d.AxisOriginMm));
                    Direction direction = part.Directions.CreateDirection(
                        ToPoint(d.AxisOriginMm), ToVector(d.AxisDirection), SmartObject.UpdateOption.WithinModeling);
                    c.RotationAxis = part.Axes.CreateAxis(p, direction, SmartObject.UpdateOption.WithinModeling);
                }
                else
                {
                    throw new ArgumentException("Unsupported pattern mode.");
                }

                if (!b.Validate()) throw new InvalidOperationException("NX rejected the pattern definition.");
                PatternFeature feature = b.CommitFeature() as PatternFeature;
                if (feature == null) throw new InvalidOperationException("NX did not return a PatternFeature.");
                return feature;
            }
            finally
            {
                Destroy(b);
            }
        }

        private static string SafeJournalId(NXObject item)
        {
            if (item == null) return null;
            string jid = item.JournalIdentifier;
            return String.IsNullOrEmpty(jid) ? item.Tag.ToString() : jid;
        }

        private static Body FirstInPartBody(Part part, Body[] bodies)
        {
            if (bodies == null) return null;
            foreach (Body body in bodies)
            {
                if (InPart(part, body) && (body.IsSolidBody || body.IsSheetBody))
                    return body;
            }
            return null;
        }

        public static List<Map> Instances(Part part, PatternFeature pattern, Feature seed)
        {
            if (!InPart(part, pattern))
                throw new ArgumentException("Work-part pattern is required.");
            Feature[] immediate = pattern.GetImmediateContainedFeatures();
            List<Map> result = new List<Map>();
            if (immediate == null || immediate.Length == 0)
                return result;

            List<Feature> instanceItems = new List<Feature>();
            List<Feature> otherItems = new List<Feature>();
            foreach (Feature item in immediate)
            {
                if (item == null || !InPart(part, item)) continue;
                if (String.Equals(item.FeatureType, "MASTER SNAPSHOT BODY", StringComparison.Ordinal))
                    continue;
                if (item is InstanceFeature)
                    instanceItems.Add(item);
                else
                    otherItems.Add(item);
            }

            List<Feature> chosen = instanceItems.Count > 0 ? instanceItems : otherItems;
            foreach (Feature item in chosen)
            {
                string instanceId = SafeJournalId(item);
                string instanceTag = item.Tag.ToString();
                Feature output = null;
                Body body = null;
                InstanceFeature inst = item as InstanceFeature;
                if (inst != null)
                {
                    Feature[] contained = inst.GetAllContainedFeatures();
                    if (contained != null)
                    {
                        Feature firstContained = null;
                        Feature firstBodyFeature = null;
                        Feature firstBodyOwner = null;
                        Body firstBody = null;
                        Feature identicalOutput = null;
                        Body identicalBody = null;
                        foreach (Feature candidate in contained)
                        {
                            if (candidate == null || !InPart(part, candidate)) continue;
                            if (firstContained == null) firstContained = candidate;
                            if (firstBodyFeature == null && candidate is BodyFeature)
                                firstBodyFeature = candidate;
                            Body candidateBody = FirstInPartBody(part, SimpleFeatureVerification.GetFeatureBodies(candidate));
                            if (firstBody == null && candidateBody != null)
                            {
                                firstBodyOwner = candidate;
                                firstBody = candidateBody;
                            }
                            if (String.Equals(candidate.FeatureType, "IDENTICAL INSTANCE OUTPUT", StringComparison.Ordinal))
                            {
                                if (identicalOutput == null || (identicalBody == null && candidateBody != null))
                                {
                                    identicalOutput = candidate;
                                    identicalBody = candidateBody;
                                }
                            }
                        }
                        if (identicalOutput != null)
                        {
                            output = identicalOutput;
                            body = identicalBody != null ? identicalBody : firstBody;
                        }
                        else if (firstBodyOwner != null)
                        {
                            output = firstBodyOwner;
                            body = firstBody;
                        }
                        else if (firstBodyFeature != null)
                        {
                            output = firstBodyFeature;
                        }
                        else
                        {
                            output = firstContained;
                        }
                    }
                }
                else
                {
                    output = item;
                }

                // UG11 Feature lacks GetBodies(); SimpleFeatureVerification.GetFeatureBodies casts to BodyFeature.
                if (body == null && output != null && inst == null)
                    body = FirstInPartBody(part, SimpleFeatureVerification.GetFeatureBodies(output));
                if (body == null && inst == null)
                    body = FirstInPartBody(part, SimpleFeatureVerification.GetFeatureBodies(item));
                if (body == null && inst != null)
                    body = FirstInPartBody(part, inst.GetAssociatedBodies());

                result.Add(new Map(StringComparer.Ordinal)
                {
                    { "instance_id", instanceId },
                    { "output_feature_id", output == null ? null : SafeJournalId(output) },
                    { "body_id", body == null ? null : SafeJournalId(body) },
                    { "instance_tag", instanceTag },
                    { "output_feature_tag", output == null ? null : output.Tag.ToString() },
                    { "body_tag", body == null ? null : body.Tag.ToString() }
                });
            }
            result.Sort(delegate(Map a, Map b)
            {
                return String.CompareOrdinal(a["instance_id"] as string, b["instance_id"] as string);
            });
            return result;
        }

        public static Ug11FeaturePatternDefinition Read(Session session, UFSession uf, Part part, PatternFeature pattern)
        {
            if (!InPart(part, pattern))
                throw new InvalidOperationException("Expected a native work-part PatternFeature.");
            return Isolated(part, delegate
            {
                PatternFeatureBuilder b = part.Features.CreatePatternFeatureBuilder(pattern);
                if (b == null) throw new InvalidOperationException("NX did not open the pattern builder.");
                try
                {
                    Feature seed = null;
                    TaggedObject[] selected = b.FeatureList != null ? b.FeatureList.GetArray() : null;
                    if (selected != null)
                    {
                        foreach (TaggedObject obj in selected)
                        {
                            Feature candidate = obj as Feature;
                            if (InPart(part, candidate))
                            {
                                seed = candidate;
                                break;
                            }
                        }
                    }
                    if (seed == null)
                    {
                        Feature[] parents = pattern.GetParents();
                        if (parents != null)
                        {
                            foreach (Feature parent in parents)
                            {
                                if (InPart(part, parent))
                                {
                                    seed = parent;
                                    break;
                                }
                            }
                        }
                    }
                    if (!InPart(part, seed))
                        throw new InvalidOperationException("Pattern must have a work-part seed feature.");

                    Point refPoint = b.ReferencePointService != null ? b.ReferencePointService.Point : null;
                    bool refInferred = b.ReferencePointService != null && b.ReferencePointService.IsReferencePointInferred;

                    Ug11FeaturePatternDefinition def = new Ug11FeaturePatternDefinition
                    {
                        FeatureTag = pattern.Tag.ToString(),
                        FeatureId = ReadSupport.RequiredJournalId(pattern, "pattern"),
                        SeedFeatureTag = seed.Tag.ToString(),
                        SeedFeatureId = ReadSupport.RequiredJournalId(seed, "pattern seed"),
                        Method = b.PatternMethod.ToString(),
                        OutputOption = b.OutputOption.ToString(),
                        ExpressionOption = b.ExpressionOption.ToString(),
                        PatternType = b.PatternService.PatternType.ToString(),
                        SeedOnly = b.PatternService.SeedOnlyToggle,
                        FrameOnly = b.PatternService.FrameOnlyToggle,
                        ReferencePointTag = refPoint == null ? null : refPoint.Tag.ToString(),
                        ReferencePointMm = refPoint == null ? null : Components(refPoint.Coordinates),
                        ReferenceInferred = refInferred,
                        Instances = Instances(part, pattern, seed)
                    };

                    if (b.PatternService.PatternType == PatternDefinition.PatternEnum.Linear)
                    {
                        RectangularPattern r = b.PatternService.RectangularDefinition;
                        if (r.XDirection == null || (r.UseYDirectionToggle && r.YDirection == null))
                            throw new InvalidOperationException("Pattern direction is missing.");
                        def.UseY = r.UseYDirectionToggle;
                        def.Orientation = b.PatternService.PatternOrientation.LinearOrientationOption.ToString();
                        def.XCount = ReadSupport.CleanZero(r.XSpacing.NCopies.Value);
                        def.XCountRhs = r.XSpacing.NCopies.RightHandSide;
                        def.XPitch = ReadSupport.CleanZero(r.XSpacing.PitchDistance.Value);
                        def.XPitchRhs = r.XSpacing.PitchDistance.RightHandSide;
                        def.XCountExpression = ExpressionData(r.XSpacing.NCopies);
                        def.XPitchExpression = ExpressionData(r.XSpacing.PitchDistance);
                        def.XSpaceType = r.XSpacing.SpaceType.ToString();
                        def.XFlip = r.XFlip;
                        def.XSymmetry = r.XSymmetryToggle;
                        def.XDirection = Components(r.XDirection.Vector);
                        def.XDirectionTag = r.XDirection.Tag.ToString();
                        def.Stagger = r.StaggerType.ToString();
                        if (r.UseYDirectionToggle)
                        {
                            def.YCount = ReadSupport.CleanZero(r.YSpacing.NCopies.Value);
                            def.YCountRhs = r.YSpacing.NCopies.RightHandSide;
                            def.YPitch = ReadSupport.CleanZero(r.YSpacing.PitchDistance.Value);
                            def.YPitchRhs = r.YSpacing.PitchDistance.RightHandSide;
                            def.YCountExpression = ExpressionData(r.YSpacing.NCopies);
                            def.YPitchExpression = ExpressionData(r.YSpacing.PitchDistance);
                            def.YSpaceType = r.YSpacing.SpaceType.ToString();
                            def.YFlip = r.YFlip;
                            def.YSymmetry = r.YSymmetryToggle;
                            def.YDirection = Components(r.YDirection.Vector);
                            def.YDirectionTag = r.YDirection.Tag.ToString();
                        }
                    }
                    else if (b.PatternService.PatternType == PatternDefinition.PatternEnum.Circular)
                    {
                        CircularPattern c = b.PatternService.CircularDefinition;
                        if (c.RotationAxis == null || c.RotationAxis.Point == null || c.RotationAxis.Direction == null)
                            throw new InvalidOperationException("Pattern rotation axis is missing.");
                        def.Count = ReadSupport.CleanZero(c.AngularSpacing.NCopies.Value);
                        def.CountRhs = c.AngularSpacing.NCopies.RightHandSide;
                        def.Angle = ReadSupport.CleanZero(c.AngularSpacing.PitchAngle.Value);
                        def.AngleRhs = c.AngularSpacing.PitchAngle.RightHandSide;
                        def.CountExpression = ExpressionData(c.AngularSpacing.NCopies);
                        def.AngleExpression = ExpressionData(c.AngularSpacing.PitchAngle);
                        def.Orientation = b.PatternService.PatternOrientation.CircularOrientationOption.ToString();
                        def.SpaceType = c.AngularSpacing.SpaceType.ToString();
                        def.PitchOption = c.AngularSpacing.UsePitchOption.ToString();
                        def.AxisOrigin = Components(c.RotationAxis.Point.Coordinates);
                        def.AxisDirection = Components(c.RotationAxis.Direction.Vector);
                        def.AxisTag = c.RotationAxis.Tag.ToString();
                        def.AxisPointTag = c.RotationAxis.Point.Tag.ToString();
                        def.AxisDirectionTag = c.RotationAxis.Direction.Tag.ToString();
                        def.IncludeSeed = c.IncludeSeedToggle;
                        def.Flip = c.Flip;
                        def.UseRadial = c.UseRadialDirectionToggle;
                        def.Stagger = c.StaggerType.ToString();
                    }
                    else
                    {
                        throw new InvalidOperationException("Unsupported native pattern type.");
                    }
                    return def;
                }
                finally
                {
                    Destroy(b);
                }
            });
        }

        public static SortedDictionary<string, Ug11FeaturePatternDefinition> CapturePatternDefinitions(
            Session session, UFSession uf, Part part)
        {
            var result = new SortedDictionary<string, Ug11FeaturePatternDefinition>(StringComparer.Ordinal);
            foreach (Feature feature in part.Features.GetFeatures())
            {
                PatternFeature pattern = feature as PatternFeature;
                if (pattern == null) continue;
                try
                {
                    Ug11FeaturePatternDefinition definition = Read(session, uf, part, pattern);
                    result.Add(definition.FeatureId, definition);
                }
                catch (M2ModelException ex)
                {
                    if (ReadSupport.IsUnknownClassError(ex, Unknown)) throw;
                    throw new M2ModelException("UNSUPPORTED_PATTERN_PRESERVATION", ex.Message, ex.Diagnostics);
                }
            }
            return result;
        }

        public static SortedDictionary<string, Ug11TagIndependentPatternDefinition> CaptureTagIndependentPatternDefinitions(
            Session session, UFSession uf, Part part)
        {
            var result = new SortedDictionary<string, Ug11TagIndependentPatternDefinition>(StringComparer.Ordinal);
            SortedDictionary<string, Ug11FeaturePatternDefinition> defs = CapturePatternDefinitions(session, uf, part);
            if (defs.Count == 0) return result;

            foreach (Ug11FeaturePatternDefinition d in defs.Values)
            {
                try
                {
                    result.Add(d.FeatureId, Ug11FeaturePatternSupport.ValidateExistingPattern(
                        session, uf, part, d, null));
                }
                catch (M2ModelException ex)
                {
                    if (ReadSupport.IsUnknownClassError(ex, Unknown)) throw;
                    throw new M2ModelException("UNSUPPORTED_PATTERN_PRESERVATION", ex.Message, ex.Diagnostics);
                }
                catch (InvalidOperationException ex)
                {
                    throw new M2ModelException("UNSUPPORTED_PATTERN_PRESERVATION", ex.Message);
                }
            }
            return result;
        }
    }
}
#endif
