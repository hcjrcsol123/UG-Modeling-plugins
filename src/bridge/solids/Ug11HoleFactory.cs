#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;
using NXOpen.GeometricUtilities;
using NXOpen.Utilities;
using ReadSupport = Ug11P2ReadSupport;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace M2NxBridge
{
    public sealed class Ug11HoleBuilderCleanupException : Exception
    {
        public Ug11HoleBuilderCleanupException(string message, Exception inner) : base(message, inner) { }
    }

    internal static class Ug11HoleFactory
    {
        private static bool IsInternalHoleType(string type)
        {
            return type == "SIMPLE HOLE" || type == "CBORE_HOLE" || type == "CSUNK_HOLE";
        }

        internal static bool IsSymbolicThreadFeature(Feature feature)
        {
            return feature != null && feature.FeatureType == "SYMBOLIC_THREAD";
        }

        internal static bool TryGetOwningSymbolicThreadFeature(Part workPart, UFSession uf, Tag objectTag, out Feature threadFeature)
        {
            threadFeature = null;
            Tag featTag;
            uf.Modl.AskObjectFeat(objectTag, out featTag);
            if (featTag == Tag.Null) return false;
            Feature owner = NXObjectManager.Get(featTag) as Feature;
            if (!IsSymbolicThreadFeature(owner) || !owner.OwningPart.Tag.Equals(workPart.Tag)) return false;
            threadFeature = owner;
            return true;
        }

        internal static List<Tag> GetSymbolicThreadArcTags(Part workPart, HolePackage package)
        {
            BodyFeature hole = FindOwnedHole(workPart, package);
            Feature thread = FindThread(hole);
            List<Tag> tags = new List<Tag>();
            if (thread != null)
                foreach (Arc arc in ThreadArcs(thread)) tags.Add(arc.Tag);
            return tags;
        }

        internal static HolePackage Create(Session session, UFSession uf, Part workPart, Body targetBody,
            M3HoleRequest request, F14ThreadStandardResult threadStandard)
        {
            if (workPart.PartUnits != BasePart.Units.Millimeters || !targetBody.IsSolidBody ||
                targetBody.IsOccurrence || !targetBody.OwningPart.Tag.Equals(workPart.Tag))
                throw new ArgumentException("Expected a solid target in the millimetre work part.");
            bool threaded = request.Kind == "threaded";
            if (!threaded && request.Kind != "simple" && request.Kind != "counterbore" && request.Kind != "countersink")
                throw new ArgumentException("Unsupported hole kind.");
            if (request.DepthMode != "blind" && request.DepthMode != "through")
                throw new ArgumentException("Unsupported depth mode.");
            if (threaded && (threadStandard == null || threadStandard.Standard != request.ThreadStandard ||
                threadStandard.Size != request.ThreadSize || threadStandard.RadialEngage != request.RadialEngage ||
                (request.Hand != "right" && request.Hand != "left")))
                throw new ArgumentException("Thread standard row or handedness does not match the request.");

            double[] p = request.PositionMm, v = request.Direction;
            Point3d position = new Point3d(p[0], p[1], p[2]);
            Vector3d direction = new Vector3d(v[0], v[1], v[2]);
            HolePackageBuilder builder = null;
            try
            {
                builder = workPart.Features.CreateHolePackageBuilder(null);
                builder.Tolerance = 0.001;
                builder.HolePosition.DistanceTolerance = 0.01;
                builder.HolePosition.ChainingTolerance = 0.0095;
                builder.HolePosition.AngleTolerance = 0.5;
                builder.BooleanOperation.Type = BooleanOperation.BooleanType.Subtract;
                builder.BooleanOperation.SetTargetBodies(new Body[] { targetBody });
                builder.HolePosition.SetAllowedEntityTypes(Section.AllowTypes.OnlyPoints);
                NXOpen.Point point = workPart.Points.CreatePoint(position);
                var rule = workPart.ScRuleFactory.CreateRuleCurveDumbFromPoints(new NXOpen.Point[] { point });
                builder.HolePosition.AddToSection(new SelectionIntentRule[] { rule }, point, null, null, position, Section.Mode.Create, false);
                NXOpen.Direction nativeDirection = workPart.Directions.CreateDirection(position, direction, SmartObject.UpdateOption.WithinModeling);
                builder.ProjectionDirection.ProjectDirectionMethod = ProjectionOptions.DirectionType.Vector;
                builder.ProjectionDirection.ProjectVector = nativeDirection;
                builder.DepthOption = HolePackageBuilder.HoleDepthOptions.ToCylinderBottom;
                builder.HoleDepthLimitOption = request.DepthMode == "blind" ? HolePackageBuilder.HoleDepthLimitOptions.Value : HolePackageBuilder.HoleDepthLimitOptions.ThroughBody;
                if (threaded)
                {
                    builder.Type = HolePackageBuilder.Types.ThreadedHole;
                    builder.ThreadStandard = request.ThreadStandard;
                    builder.ThreadSize = request.ThreadSize;
                    builder.RadialEngageOption = request.RadialEngage;
                    builder.ThreadRotation = request.Hand == "right" ? HolePackageBuilder.ThreadRotationOptions.Right : HolePackageBuilder.ThreadRotationOptions.Left;
                    builder.ThreadLengthOption = HolePackageBuilder.ThreadLengthOptions.Custom;
                    // Selecting an inch row changes both depth units even on a metric part.
                    Unit mmUnit = workPart.UnitCollection.FindObject("MilliMeter");
                    builder.ThreadDepth.Units = mmUnit;
                    builder.ThreadDepth.RightHandSide = FormatDouble(request.ThreadDepthMm);
                    if (request.DepthMode == "blind")
                    {
                        builder.ThreadedHoleDepth.Units = mmUnit;
                        builder.ThreadedHoleDepth.RightHandSide = FormatDouble(request.HoleDepthMm);
                        builder.ThreadedTipAngle.RightHandSide = FormatDouble(
                            request.TipAngleDeg.HasValue ? request.TipAngleDeg.Value : 118.0);
                    }
                    builder.ThreadedStartChamferEnabled = false;
                    builder.ThreadedEndChamferEnabled = false;
                    builder.ThreadedReliefEnabled = false;
                    builder.ReliefChamferEnabled = false;
                }
                else
                {
                    builder.Type = HolePackageBuilder.Types.GeneralHole;
                    builder.GeneralHoleForm = request.Kind == "simple" ? HolePackageBuilder.HoleForms.Simple : request.Kind == "counterbore" ? HolePackageBuilder.HoleForms.Counterbored : HolePackageBuilder.HoleForms.Countersink;
                    Expression dia = request.Kind == "simple" ? builder.GeneralSimpleHoleDiameter : request.Kind == "counterbore" ? builder.GeneralCounterboreHoleDiameter : builder.GeneralCountersinkHoleDiameter;
                    Expression depth = request.Kind == "simple" ? builder.GeneralSimpleHoleDepth : request.Kind == "counterbore" ? builder.GeneralCounterboreHoleDepth : builder.GeneralCountersinkHoleDepth;
                    dia.RightHandSide = FormatDouble(request.DiameterMm);
                    if (request.DepthMode == "blind") depth.RightHandSide = FormatDouble(request.HoleDepthMm);
                    if (request.DepthMode == "blind")
                    {
                        builder.GeneralTipAngle.RightHandSide = FormatDouble(
                            request.TipAngleDeg.HasValue ? request.TipAngleDeg.Value : 118.0);
                    }
                    if (request.Kind == "counterbore") { builder.GeneralCounterboreDiameter.RightHandSide = FormatDouble(request.CounterboreDiameterMm); builder.GeneralCounterboreDepth.RightHandSide = FormatDouble(request.CounterboreDepthMm); }
                    if (request.Kind == "countersink") { builder.GeneralCountersinkDiameter.RightHandSide = FormatDouble(request.CountersinkDiameterMm); builder.GeneralCountersinkAngle.RightHandSide = FormatDouble(request.CountersinkAngleDeg); }
                }
                if (!builder.Validate()) throw new InvalidOperationException("NX rejected the hole definition.");
                HolePackage result = builder.CommitFeature() as HolePackage;
                if (result == null) throw new InvalidOperationException("NX did not return a HolePackage.");
                return result;
            }
            finally { if (builder != null) Destroy(builder); }
        }

        internal static Map Read(Session session, UFSession uf, Part workPart, HolePackage package)
        {
            if (workPart.PartUnits != BasePart.Units.Millimeters || package.IsOccurrence ||
                !package.OwningPart.Tag.Equals(workPart.Tag))
                throw new ArgumentException("Expected a HolePackage in the millimetre work part.");

            // Capture persistent expressions before opening an edit builder.
            BodyFeature hole = FindOwnedHole(workPart, package);
            Feature thread = FindThread(hole);
            List<Map> expressions = new List<Map>();
            AddExpressions(package, expressions);
            AddExpressions(hole, expressions);
            if (thread != null) AddExpressions(thread, expressions);
            AddExclusivePackageExpressions(workPart, package, hole, thread, expressions);

            const string unknown = "M3_ANALYSIS_STATE_UNKNOWN";
            try
            {
                // Opening the edit builder also creates temporary unused-form expressions.
                HashSet<Tag> persistentExpressionTags = new HashSet<Tag>();
                foreach (Expression e in workPart.Expressions) persistentExpressionTags.Add(e.Tag);
                return ReadSupport.ReadWithUndoMark(workPart, unknown, delegate
                {
                    HolePackageBuilder builder = workPart.Features.CreateHolePackageBuilder(package);
                    try
                    {
                        Map result = ReadDefinition(workPart, uf, package, hole, thread, builder,
                            persistentExpressionTags, expressions);
                        result["feature_expressions"] = expressions;
                        return result;
                    }
                    finally
                    {
                        // ReadWithUndoMark otherwise translates unrecognized exceptions to MODEL_READ_FAILED.
                        try { Destroy(builder); }
                        catch (Ug11HoleBuilderCleanupException ex)
                        {
                            throw ReadSupport.NativeCleanupUnknownException(unknown, "HolePackageBuilder.Destroy", ex, null);
                        }
                    }
                });
            }
            catch (M2ModelException ex)
            {
                if (ex.Code != unknown) throw;
                throw new Ug11HoleBuilderCleanupException(ex.Message, ex);
            }
        }

        private static Map ReadDefinition(Part part, UFSession uf, HolePackage feature, BodyFeature hole,
            Feature thread, HolePackageBuilder b, HashSet<Tag> persistentExpressionTags, List<Map> expressions)
        {
            Point3d[] origins; Vector3d[] directions;
            feature.GetOrigins(out origins); feature.GetDirections(out directions);
            if (origins == null || origins.Length != 1 || directions == null || directions.Length != 1) throw new InvalidOperationException("Expected exactly one native hole position and direction.");
            bool threaded = b.Type == HolePackageBuilder.Types.ThreadedHole;
            string kind;
            if (threaded) kind = "threaded";
            else if (b.Type != HolePackageBuilder.Types.GeneralHole) throw new InvalidOperationException("Unexpected native hole type.");
            else if (b.GeneralHoleForm == HolePackageBuilder.HoleForms.Simple) kind = "simple";
            else if (b.GeneralHoleForm == HolePackageBuilder.HoleForms.Counterbored) kind = "counterbore";
            else if (b.GeneralHoleForm == HolePackageBuilder.HoleForms.Countersink) kind = "countersink";
            else throw new InvalidOperationException("Unexpected native hole form.");
            string mode = b.HoleDepthLimitOption == HolePackageBuilder.HoleDepthLimitOptions.Value ? "blind" : b.HoleDepthLimitOption == HolePackageBuilder.HoleDepthLimitOptions.ThroughBody ? "through" : null;
            if (mode == null) throw new InvalidOperationException("Unexpected native hole depth limit.");
            Map d = new Map();
            d["feature_id"] = feature.JournalIdentifier;
            d["feature_tag"] = feature.Tag.ToString();
            d["kind"] = kind;
            d["depth_mode"] = mode;
            d["position_mm"] = P(origins[0]);
            d["direction"] = V(directions[0]);
            d["native_type"] = b.Type.ToString();
            d["native_form"] = b.GeneralHoleForm.ToString();
            d["native_depth_option"] = b.DepthOption.ToString();
            d["native_depth_limit"] = b.HoleDepthLimitOption.ToString();
            d["tolerance"] = b.Tolerance;
            d["section_distance_tolerance"] = b.HolePosition.DistanceTolerance;
            d["section_chaining_tolerance"] = b.HolePosition.ChainingTolerance;
            d["section_angle_tolerance"] = b.HolePosition.AngleTolerance;
            d["section_id"] = b.HolePosition.JournalIdentifier;
            d["section_tag"] = b.HolePosition.Tag.ToString();
            d["direction_method"] = b.ProjectionDirection.ProjectDirectionMethod.ToString();
            NXOpen.Direction pd = b.ProjectionDirection.ProjectVector;
            if (pd == null) throw new InvalidOperationException("Missing native projection direction.");
            d["projection_direction"] = V(pd.Vector);
            d["projection_direction_origin_mm"] = P(pd.Origin);
            d["direction_id"] = pd.JournalIdentifier;
            d["direction_tag"] = pd.Tag.ToString();
            d["boolean_type"] = b.BooleanOperation.Type.ToString();
            Body[] bodies = b.BooleanOperation.GetTargetBodies();
            if (bodies == null || bodies.Length != 1 || bodies[0] == null) throw new InvalidOperationException("Expected exactly one native boolean target.");
            d["target_body_ids"] = new string[] { bodies[0].JournalIdentifier };
            d["target_body_tags"] = new string[] { bodies[0].Tag.ToString() };
            ReadSection(b.HolePosition, origins[0], pd.Vector, directions[0], d);
            Expression dia = kind == "simple" ? b.GeneralSimpleHoleDiameter : kind == "counterbore" ? b.GeneralCounterboreHoleDiameter : kind == "countersink" ? b.GeneralCountersinkHoleDiameter : b.TapDrillDiameter;
            Expression depth = kind == "simple" ? b.GeneralSimpleHoleDepth : kind == "counterbore" ? b.GeneralCounterboreHoleDepth : kind == "countersink" ? b.GeneralCountersinkHoleDepth : b.ThreadedHoleDepth;
            d["diameter_mm"] = dia.Value;
            d["diameter_expression_id"] = dia.JournalIdentifier;
            d["hole_depth_mm"] = mode == "blind" ? (object)depth.Value : null;
            d["hole_depth_expression_id"] = mode == "blind" ? depth.JournalIdentifier : null;
            d["tip_angle_deg"] = (threaded ? b.ThreadedTipAngle : b.GeneralTipAngle).Value;
            if (kind == "counterbore")
            {
                d["counterbore_diameter_mm"] = b.GeneralCounterboreDiameter.Value;
                d["counterbore_depth_mm"] = b.GeneralCounterboreDepth.Value;
                d["counterbore_diameter_expression_id"] = b.GeneralCounterboreDiameter.JournalIdentifier;
                d["counterbore_depth_expression_id"] = b.GeneralCounterboreDepth.JournalIdentifier;
            }
            if (kind == "countersink")
            {
                d["countersink_diameter_mm"] = b.GeneralCountersinkDiameter.Value;
                d["countersink_angle_deg"] = b.GeneralCountersinkAngle.Value;
                d["countersink_diameter_expression_id"] = b.GeneralCountersinkDiameter.JournalIdentifier;
                d["countersink_angle_expression_id"] = b.GeneralCountersinkAngle.JournalIdentifier;
            }
            string expected = kind == "counterbore" ? "CBORE_HOLE" : kind == "countersink" ? "CSUNK_HOLE" : "SIMPLE HOLE";
            if (hole.FeatureType != expected || !feature.GetBodies()[0].Tag.Equals(bodies[0].Tag) ||
                threaded != (thread != null))
                throw new InvalidOperationException("Hole package and internal features disagree.");
            d["hole_ownership"] = HoleOwnership(feature, hole, dia, mode == "blind" ? depth : null);
            if (threaded)
            {
                ReadThread(part, uf, feature, hole, thread, b, d);
                // UG11 can omit disabled relief and chamfer expressions from GetExpressions().
                var ownedTags = new HashSet<Tag> { feature.Tag, hole.Tag, thread.Tag };
                foreach (Expression e in new Expression[] {
                    b.ThreadedReliefDiameter, b.ThreadedReliefAngle, b.ThreadedReliefDepth,
                    b.ThreadedStartChamferDiameter, b.ThreadedStartChamferAngle,
                    b.ThreadedEndChamferDiameter, b.ThreadedEndChamferAngle })
                {
                    if (e == null || !persistentExpressionTags.Contains(e.Tag)) continue;
                    string tag = e.Tag.ToString();
                    if (expressions.Exists(row => (string)row["tag"] == tag)) continue;
                    Feature owner = e.GetOwningFeature();
                    Feature[] users = e.GetUsingFeatures();
                    bool allUsersOwned = users == null || Array.TrueForAll(users,
                        u => u != null && ownedTags.Contains(u.Tag));
                    if ((owner == null || ownedTags.Contains(owner.Tag)) && allUsersOwned)
                        AddExpression(e, feature, expressions);
                }
            }
            return d;
        }

        private static void ReadSection(Section section, Point3d origin, Vector3d projection, Vector3d direction, Map d)
        {
            SectionData[] data;
            section.GetSectionData(out data);
            try
            {
                if (data.Length != 1) throw new InvalidOperationException("Expected one hole section.");
                SelectionIntentRule[] rules;
                data[0].GetRules(out rules);
                SectionElementData[] elements;
                data[0].GetSectionElementsData(out elements);
                try
                {
                    if (rules.Length != 1 || elements.Length != 1)
                        throw new InvalidOperationException("Expected one point rule and one section element.");
                    // The UG11 curve rule cannot cast a point to Curve. Read the element directly.
                    DisplayableObject scEl, start, end;
                    Point3d sp, ep;
                    elements[0].GetSectionElementData1(out scEl, out start, out sp, out end, out ep);
                    NXOpen.Point point = scEl as NXOpen.Point;
                    if (point == null || !ReadSupport.PointNearlyEqual(point.Coordinates, origin) ||
                        !ReadSupport.VectorNearArray(V(projection), V(direction), 1e-8))
                        throw new InvalidOperationException("Hole section or projection differs from the package frame.");
                    d["rule_types"] = new string[] { rules[0].Type.ToString() };
                    d["section_collected_tags"] = new string[] { point.Tag.ToString() };
                    d["section_association_verified"] = rules[0] is CurveDumbRule;
                    d["point_id"] = d["section_source_point_id"] = point.JournalIdentifier;
                    d["point_tag"] = d["section_source_point_tag"] = point.Tag.ToString();
                    d["point_coordinates_mm"] = d["section_source_point_coordinates_mm"] = P(point.Coordinates);
                }
                finally { foreach (SectionElementData element in elements) element.Dispose(); }
            }
            finally { foreach (SectionData item in data) item.Dispose(); }
        }

        private static BodyFeature FindOwnedHole(Part part, HolePackage package)
        {
            Body[] packageBodies = package.GetBodies();
            if (packageBodies.Length != 1) throw new InvalidOperationException("Expected one package body.");
            Feature[] parents = package.GetParents();
            Expression[] expressions = package.GetExpressions();
            string id = package.JournalIdentifier;
            string childId = id.EndsWith(")", StringComparison.Ordinal) ? id.Insert(id.Length - 1, ":1A") : id + ":1A";
            BodyFeature match = null;
            foreach (Feature candidate in part.Features)
            {
                BodyFeature hole = candidate as BodyFeature;
                if (hole == null || !hole.IsInternal || !IsInternalHoleType(hole.FeatureType)) continue;
                if (!SameBodies(hole.GetBodies(), packageBodies) || !SameFeatures(hole.GetParents(), parents)) continue;
                if (hole.JournalIdentifier != childId && SharedExpressionTags(hole.GetExpressions(), expressions).Count == 0)
                    continue;
                if (match != null) throw new InvalidOperationException("Ambiguous internal hole ownership.");
                match = hole;
            }
            if (match == null) throw new InvalidOperationException("Missing internal hole for " + id);
            foreach (Feature feature in part.Features)
            {
                HolePackage other = feature as HolePackage;
                if (other == null || other.Tag.Equals(package.Tag)) continue;
                if (SameBodies(other.GetBodies(), packageBodies) && SameFeatures(other.GetParents(), parents) &&
                    SharedExpressionTags(other.GetExpressions(), match.GetExpressions()).Count != 0)
                    throw new InvalidOperationException("Internal hole also matches another package.");
            }
            return match;
        }

        private static Map HoleOwnership(HolePackage package, BodyFeature hole, Expression diameter, Expression depth)
        {
            Body[] packageBodies = package.GetBodies();
            Feature[] packageParents = package.GetParents();
            Expression[] packageExpressions = package.GetExpressions();
            return new Map {
                { "id", hole.JournalIdentifier }, { "tag", hole.Tag.ToString() }, { "feature_type", hole.FeatureType },
                { "is_internal", hole.IsInternal }, { "timestamp", hole.Timestamp }, { "package_timestamp", package.Timestamp },
                { "parent_ids", FeatureIds(hole.GetParents()) }, { "parent_tags", FeatureTags(hole.GetParents()) },
                { "package_parent_ids", FeatureIds(packageParents) }, { "package_parent_tags", FeatureTags(packageParents) },
                { "body_ids", BodyIds(hole.GetBodies()) }, { "body_tags", BodyTags(hole.GetBodies()) },
                { "package_body_ids", BodyIds(packageBodies) }, { "package_body_tags", BodyTags(packageBodies) },
                { "shared_expression_tags", SharedExpressionTags(hole.GetExpressions(), packageExpressions).ToArray() },
                { "diameter_expression_tag", diameter.Tag.ToString() }, { "depth_expression_tag", depth != null ? depth.Tag.ToString() : null },
                { "matching_internal_hole_count", 1 }, { "other_matching_package_count", 0 }
            };
        }

        private static Feature FindThread(BodyFeature hole)
        {
            Feature match = null;
            foreach (Feature child in hole.GetChildren())
            {
                if (!IsSymbolicThreadFeature(child) || !child.IsInternal) continue;
                foreach (Feature parent in child.GetParents())
                {
                    if (!parent.Tag.Equals(hole.Tag)) continue;
                    if (match != null) throw new InvalidOperationException("Ambiguous internal symbolic thread.");
                    match = child;
                }
            }
            return match;
        }

        private static Arc[] ThreadArcs(Feature thread)
        {
            NXObject[] entities = thread.GetEntities();
            if (entities.Length != 2 || !(entities[0] is Arc) || !(entities[1] is Arc) ||
                entities[0].Tag.Equals(entities[1].Tag))
                throw new InvalidOperationException("Expected two distinct symbolic thread arcs.");
            return new Arc[] { (Arc)entities[0], (Arc)entities[1] };
        }

        private static Map ArcGeometry(UFSession uf, Arc arc)
        {
            IntPtr evaluator;
            uf.Eval.Initialize(arc.Tag, out evaluator);
            try
            {
                UFEval.Arc geometry;
                uf.Eval.AskArc(evaluator, out geometry);
                return new Map {
                    { "center_mm", P(arc.CenterPoint) }, { "orientation_center_mm", geometry.center },
                    { "radius_mm", geometry.radius }, { "orientation_x", geometry.x_axis },
                    { "orientation_y", geometry.y_axis }, { "start_angle_rad", geometry.limits[0] },
                    { "end_angle_rad", geometry.limits[1] }
                };
            }
            finally
            {
                try { uf.Eval.Free(evaluator); }
                catch (Exception ex)
                {
                    throw ReadSupport.NativeCleanupUnknownException("M3_ANALYSIS_STATE_UNKNOWN", "UFEval.Free", ex, null);
                }
            }
        }

        private static double ThreadValue(Part part, string text, out string expressionId)
        {
            // UF returns e.g. "p105=0.05 // Used By ...". Value resolves the inch RHS in part units.
            string lhs = text.Split('=')[0].Trim();
            double literal;
            if (Double.TryParse(lhs, NumberStyles.Float, CultureInfo.InvariantCulture, out literal))
            {
                expressionId = null;
                return literal;
            }
            Expression expression = part.Expressions.FindObject(lhs);
            expressionId = expression.JournalIdentifier;
            return expression.Value;
        }

        private static void ReadThread(Part part, UFSession uf, HolePackage package, BodyFeature hole,
            Feature t, HolePackageBuilder b, Map d)
        {
            Feature[] parents = t.GetParents();
            List<string> shared = SharedExpressionTags(t.GetExpressions(), package.GetExpressions());
            List<string> symbolTags = new List<string>();
            List<Map> symbolRecords = new List<Map>();
            List<Map> symbolGeometry = new List<Map>();
            foreach (Arc symbol in ThreadArcs(t))
            {
                symbolTags.Add(symbol.Tag.ToString());
                symbolRecords.Add(new Map { { "tag", symbol.Tag.ToString() }, { "id", symbol.JournalIdentifier }, { "type", symbol.GetType().FullName }, { "owner_thread_id", t.JournalIdentifier } });
                symbolGeometry.Add(ArcGeometry(uf, symbol));
            }
            symbolTags.Sort(StringComparer.Ordinal);
            symbolGeometry.Sort(delegate(Map left, Map right) {
                return String.CompareOrdinal(M2Json.CanonicalText(left), M2Json.CanonicalText(right));
            });
            d["thread_symbol_curve_tags"] = symbolTags.ToArray();
            d["thread_symbol_entities"] = symbolRecords;
            d["thread_symbol_geometry"] = symbolGeometry;
            d["thread_ownership"] = new Map {
                { "tag", t.Tag.ToString() }, { "id", t.JournalIdentifier }, { "is_internal", t.IsInternal },
                { "feature_type", t.FeatureType }, { "timestamp", t.Timestamp },
                { "parent_ids", FeatureIds(parents) }, { "parent_tags", FeatureTags(parents) },
                { "shared_expression_tags", shared.ToArray() }
            };

            UFModl.SymbThreadData td;
            uf.Modl.AskSymbThreadParms(t.Tag, out td);
            d["thread_readback_source"] = "uf_modl_ask_symb_thread_parms";
            d["thread_id"] = t.JournalIdentifier;
            d["thread_tag"] = t.Tag.ToString();
            d["thread_parent_ids"] = FeatureIds(parents);
            d["thread_type"] = "Symbolic";
            d["thread_starts"] = td.num_starts;
            d["thread_tapered"] = td.tapered != 0;
            if (td.rotation != 1 && td.rotation != 2) throw new InvalidOperationException("Unknown thread rotation.");
            d["hand"] = td.rotation == 1 ? "right" : "left";
            string lengthId, pitchId, unused;
            d["thread_depth_mm"] = ThreadValue(part, td.length, out lengthId);
            d["thread_length_expression_id"] = lengthId;
            d["thread_major_diameter_mm"] = ThreadValue(part, td.major_dia, out unused);
            d["thread_minor_diameter_mm"] = ThreadValue(part, td.minor_dia, out unused);
            double tap = ThreadValue(part, td.tapped_dia, out unused);
            d["tap_drill_diameter_mm"] = tap;
            double pitch = ThreadValue(part, td.pitch, out pitchId);
            d["pitch_mm"] = pitch;
            d["pitch_expression_id"] = pitchId;
            if (pitchId != null) d["pitch_expression_value_mm"] = pitch;
            d["thread_angle_deg"] = ThreadValue(part, td.angle, out unused);

            Face cylinder = NXObjectManager.Get(td.cyl_face) as Face;
            bool internalThread;
            d["thread_face_definition"] = ValidateThreadCylinder(uf, package, hole, cylinder, tap, out internalThread);
            d["thread_internal"] = internalThread;
            d["thread_internal_proof"] = "cylindrical_face_void_side";
            d["thread_cylindrical_face"] = FaceRecord(cylinder);

            // UG11 can return a Plane despite the UF field name.
            const string invalidStart = "Expected a planar thread start object.";
            var startObj = NXObjectManager.Get(td.start_face);
            NXOpen.Plane plane = startObj as NXOpen.Plane;
            Face start = startObj as Face;
            Map startRecord;
            double[] origin, normal;
            if (plane != null)
            {
                if (plane.IsOccurrence || plane.OwningPart == null || !plane.OwningPart.Tag.Equals(part.Tag))
                    throw new InvalidOperationException(invalidStart);
                origin = P(plane.Origin);
                normal = V(plane.Normal);
                double length = ReadSupport.Length3(normal);
                if (!Array.TrueForAll(origin, ReadSupport.IsFinite) || !ReadSupport.IsFinite(length) || length == 0)
                    throw new InvalidOperationException(invalidStart);
                for (int i = 0; i < 3; i++) normal[i] /= length;
                startRecord = new Map {
                    { "type", plane.GetType().Name }, { "tag", plane.Tag.ToString() }, { "id", plane.JournalIdentifier }
                };
            }
            else if (start != null && start.SolidFaceType == Face.FaceType.Planar &&
                start.GetBody().Tag.Equals(cylinder.GetBody().Tag))
            {
                startRecord = FaceRecord(start);
                int type, sense;
                double radius, data;
                origin = new double[3];
                normal = new double[3];
                uf.Modl.AskFaceData(start.Tag, out type, origin, normal, new double[6], out radius, out data, out sense);
                for (int i = 0; i < 3; i++) normal[i] *= sense;
            }
            else throw new InvalidOperationException(invalidStart);
            startRecord["origin_mm"] = origin;
            startRecord["normal"] = normal;
            d["thread_start_object"] = startRecord;

            d["thread_standard"] = d["package_thread_standard"] = b.ThreadStandard;
            d["thread_size"] = d["package_thread_size"] = b.ThreadSize;
            d["radial_engage"] = d["package_radial_engage"] = b.RadialEngageOption;
            d["package_thread_rotation"] = b.ThreadRotation.ToString();
            d["package_thread_depth_mm"] = b.ThreadDepth.Value;
            d["thread_length_option"] = b.ThreadLengthOption.ToString();
            d["threaded_start_chamfer_enabled"] = b.ThreadedStartChamferEnabled;
            d["threaded_end_chamfer_enabled"] = b.ThreadedEndChamferEnabled;
            d["threaded_relief_enabled"] = b.ThreadedReliefEnabled;
            d["relief_chamfer_enabled"] = b.ReliefChamferEnabled;
        }

        private static Map FaceRecord(Face face)
        {
            Body body = face.GetBody();
            return new Map {
                { "type", face.GetType().FullName }, { "tag", face.Tag.ToString() },
                { "id", face.JournalIdentifier }, { "body_tag", body.Tag.ToString() }, { "body_id", body.JournalIdentifier }
            };
        }

        private static Map ValidateThreadCylinder(UFSession uf, HolePackage package, BodyFeature hole, Face selected,
            double tap, out bool internalThread)
        {
            if (selected == null) throw new InvalidOperationException("Thread has no selected native cylindrical face.");
            Body[] bodies = package.GetBodies();
            if (bodies == null || bodies.Length != 1 || selected.GetBody() == null || !selected.GetBody().Tag.Equals(bodies[0].Tag))
                throw new InvalidOperationException("Thread face does not belong to the package target body.");
            Face[] holeFaces = hole.GetFaces(); bool listed = false;
            if (holeFaces != null) foreach (Face candidate in holeFaces) if (candidate != null && candidate.Tag.Equals(selected.Tag)) listed = true;
            if (!listed) throw new InvalidOperationException("Thread face is not a face of the proven internal hole.");
            Point3d[] origins; Vector3d[] directions; package.GetOrigins(out origins); package.GetDirections(out directions);
            if (origins == null || origins.Length != 1 || directions == null || directions.Length != 1) throw new InvalidOperationException("Hole frame is unavailable.");
            double[] p = P(origins[0]), axis = V(directions[0]);
            double n = Math.Sqrt(axis[0]*axis[0] + axis[1]*axis[1] + axis[2]*axis[2]);
            if (Double.IsNaN(n) || Double.IsInfinity(n) || n < 1e-12) throw new InvalidOperationException("Hole direction is invalid.");
            for (int i=0;i<3;i++) axis[i] /= n;
            int count = 0; double[] chosenPoint = null, chosenAxis = null, chosenBox = null; double chosenRadius = 0;
            foreach (Face candidate in bodies[0].GetFaces())
            {
                int type, sense; double radius, radiusData; double[] point = new double[3], dir = new double[3], box = new double[6];
                uf.Modl.AskFaceData(candidate.Tag, out type, point, dir, box, out radius, out radiusData, out sense);
                if (type != UFConstants.UF_MODL_CYLINDRICAL_FACE || Double.IsNaN(radius) || Double.IsInfinity(radius) || Math.Abs(radius-tap/2) > 1e-6) continue;
                double length = Math.Sqrt(dir[0]*dir[0]+dir[1]*dir[1]+dir[2]*dir[2]);
                if (Double.IsNaN(length) || Double.IsInfinity(length) || length < 1e-12) continue;
                double dot = (dir[0]*axis[0]+dir[1]*axis[1]+dir[2]*axis[2])/length;
                double x=point[0]-p[0], y=point[1]-p[1], z=point[2]-p[2], axial=x*axis[0]+y*axis[1]+z*axis[2];
                double offset=Math.Sqrt((x-axial*axis[0])*(x-axial*axis[0])+(y-axial*axis[1])*(y-axial*axis[1])+(z-axial*axis[2])*(z-axial*axis[2]));
                if (Double.IsNaN(offset) || Double.IsInfinity(offset) || Math.Abs(dot)<1-1e-9 || offset>1e-6) continue;
                count++;
                if (candidate.Tag.Equals(selected.Tag)) { chosenPoint=point; chosenAxis=dir; chosenBox=box; chosenRadius=radius; }
            }
            if (chosenPoint == null) throw new InvalidOperationException("Thread cylinder is not a coaxial tap-diameter face of the hole.");
            double chosenLength = Math.Sqrt(chosenAxis[0]*chosenAxis[0]+chosenAxis[1]*chosenAxis[1]+chosenAxis[2]*chosenAxis[2]);
            double sign = chosenAxis[0]*axis[0] + chosenAxis[1]*axis[1] + chosenAxis[2]*axis[2] < 0 ? -1.0 : 1.0;
            for (int i=0;i<3;i++) chosenAxis[i] = sign*chosenAxis[i]/chosenLength;
            double projection = chosenPoint[0]*chosenAxis[0] + chosenPoint[1]*chosenAxis[1] + chosenPoint[2]*chosenAxis[2];
            for (int i=0;i<3;i++) chosenPoint[i] -= projection*chosenAxis[i];
            internalThread = HasInternalThreadWall(uf, bodies[0], chosenPoint, chosenAxis, chosenBox, chosenRadius);
            return new Map { { "face_tag", selected.Tag.ToString() }, { "face_id", selected.JournalIdentifier },
                { "body_tag", bodies[0].Tag.ToString() }, { "axis_point_mm", chosenPoint }, { "axis_direction", chosenAxis },
                { "bbox_mm", chosenBox }, { "radius_mm", chosenRadius }, { "coaxial_tap_cylinder_count", count },
                { "listed_by_internal_hole", listed } };
        }

        // UG11 11.0.0.33 can report different internal flags for the same symbolic thread.
        private static bool HasInternalThreadWall(UFSession uf, Body targetBody, double[] axisPoint,
            double[] axis, double[] box, double radius)
        {
            // Project the face box center onto the validated cylinder axis.
            double axial = 0.0;
            for (int i = 0; i < 3; i++)
                axial += ((box[i] + box[i + 3]) * 0.5 - axisPoint[i]) * axis[i];
            double[] radial = ReadSupport.Cross3(axis, Math.Abs(axis[0]) < 0.8
                ? new double[] { 1, 0, 0 } : new double[] { 0, 1, 0 });
            ReadSupport.Normalize3(radial);
            double delta = Math.Min(0.01, radius / 10.0);
            double[] inner = new double[3], outer = new double[3];
            for (int i = 0; i < 3; i++)
            {
                double mid = axisPoint[i] + axial * axis[i];
                inner[i] = mid + (radius - delta) * radial[i];
                outer[i] = mid + (radius + delta) * radial[i];
            }
            int innerStatus, outerStatus;
            uf.Modl.AskPointContainment(inner, targetBody.Tag, out innerStatus);
            uf.Modl.AskPointContainment(outer, targetBody.Tag, out outerStatus);
            return innerStatus == 2 && outerStatus == 1;
        }

        private static void Destroy(Builder builder)
        {
            try { builder.Destroy(); }
            catch (Exception error) { throw new Ug11HoleBuilderCleanupException("NX Hole builder destruction failed; model state is unknown.", error); }
        }
        private static void AddExpressions(Feature feature, List<Map> list)
        {
            foreach (Expression expression in feature.GetExpressions()) AddExpression(expression, feature, list);
        }
        private static void AddExclusivePackageExpressions(Part workPart, HolePackage package, BodyFeature hole,
            Feature thread, List<Map> expressions)
        {
            var ownedTags = new HashSet<Tag> { package.Tag, hole.Tag };
            if (thread != null) ownedTags.Add(thread.Tag);
            var already = new HashSet<string>(StringComparer.Ordinal);
            foreach (Map row in expressions) already.Add((string)row["tag"]);

            foreach (Expression e in workPart.Expressions)
            {
                if (already.Contains(e.Tag.ToString())) continue;
                Feature owner = e.GetOwningFeature();
                Feature[] users = e.GetUsingFeatures();
                bool ownerOwned = owner != null && ownedTags.Contains(owner.Tag);
                bool allUsersOwned = users != null && Array.TrueForAll(users,
                    delegate(Feature u) { return u != null && ownedTags.Contains(u.Tag); });
                bool hasOwnedUser = users != null && users.Length > 0 && allUsersOwned;
                if ((ownerOwned || hasOwnedUser) && (owner == null || ownerOwned) && allUsersOwned)
                {
                    AddExpression(e, null, expressions);
                    already.Add(e.Tag.ToString());
                }
            }
        }
        private static void AddExpression(Expression expression, Feature feature, List<Map> list)
        {
                string type = expression.Type;
                object value;
                switch (type.ToLowerInvariant())
                {
                    case "number": value = expression.Value; break;
                    case "integer": value = expression.IntegerValue; break;
                    case "boolean": value = expression.BooleanValue; break;
                    case "string": value = expression.StringValue; break;
                    case "point": value = P(expression.PointValue); break;
                    case "vector": value = V(expression.VectorValue); break;
                    default: throw new InvalidOperationException("Unsupported native expression type: " + type);
                }
                Feature owner = expression.GetOwningFeature();
                Map item = new Map();
                item["id"] = expression.JournalIdentifier; item["tag"] = expression.Tag.ToString(); item["name"] = expression.Name;
                item["type"] = type; item["value"] = value; item["rhs"] = expression.RightHandSide;
                item["listed_by_feature_id"] = feature == null ? null : feature.JournalIdentifier;
                item["owner_feature_id"] = owner == null ? null : owner.JournalIdentifier;
                item["owner_feature_tag"] = owner == null ? null : owner.Tag.ToString();
                Feature[] users = expression.GetUsingFeatures() ?? new Feature[0];
                item["user_feature_ids"] = FeatureIds(users); item["user_feature_tags"] = FeatureTags(users);
                list.Add(item);
        }
        private static string FormatDouble(double value) { return value.ToString("R", CultureInfo.InvariantCulture); }
        private static bool Contains(Expression[] expressions, Expression expression) { foreach (Expression e in expressions) if (e.Tag.Equals(expression.Tag)) return true; return false; }
        private static List<string> SharedExpressionTags(Expression[] a, Expression[] b) { List<string> result = new List<string>(); foreach (Expression e in a) if (Contains(b, e)) result.Add(e.Tag.ToString()); return result; }
        private static bool SameFeatures(Feature[] a, Feature[] b) { if (a.Length != b.Length) return false; HashSet<string> tags = new HashSet<string>(); foreach (Feature f in a) tags.Add(f.Tag.ToString()); foreach (Feature f in b) if (!tags.Remove(f.Tag.ToString())) return false; return tags.Count == 0; }
        private static bool SameBodies(Body[] a, Body[] b) { if (a.Length != b.Length) return false; HashSet<string> tags = new HashSet<string>(); foreach (Body f in a) tags.Add(f.Tag.ToString()); foreach (Body f in b) if (!tags.Remove(f.Tag.ToString())) return false; return tags.Count == 0; }
        private static string[] FeatureIds(Feature[] a) { List<string> r = new List<string>(); foreach (Feature f in a) r.Add(f.JournalIdentifier); return r.ToArray(); }
        private static string[] FeatureTags(Feature[] a) { List<string> r = new List<string>(); foreach (Feature f in a) r.Add(f.Tag.ToString()); return r.ToArray(); }
        private static string[] BodyIds(Body[] a) { List<string> r = new List<string>(); foreach (Body f in a) r.Add(f.JournalIdentifier); return r.ToArray(); }
        private static string[] BodyTags(Body[] a) { List<string> r = new List<string>(); foreach (Body f in a) r.Add(f.Tag.ToString()); return r.ToArray(); }
        private static double[] P(Point3d p) { return new double[] { p.X, p.Y, p.Z }; }
        private static double[] V(Vector3d p) { return new double[] { p.X, p.Y, p.Z }; }
    }
}
#endif
