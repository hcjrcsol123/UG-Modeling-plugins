#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NXOpen.Utilities;
using NxSketchMcp.M2;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Read = Ug11P2ReadSupport;
using Threads = M2NxBridge.Ug11ThreadSupport;

namespace M2NxBridge
{
    internal sealed class Ug11GrooveBaseline
    {
        // Guide IDs are live evidence only. Reopen compares the indexed spline data.
        internal object[] GuideGeometry = new object[3];
        internal SortedDictionary<string, Dictionary<string, object>> PersistentDefinitions =
            new SortedDictionary<string, Map>(StringComparer.Ordinal);
    }

    internal sealed class Ug11HelicalGrooveState
    {
        internal M2ModelBinding Binding;
        internal M7HelicalGrooveRequest Request;
        internal bool Consumed;
        internal string Key;
        internal double[] AxisU, AxisV, AxisW;
        internal double[] Z, Radius;
        internal Map OutputGeometry;
        internal Ug11GrooveBaseline Before, After;

        internal Point3d Point(int vertex, double u)
        {
            double turns = Request.LengthMm / Request.LeadMm;
            double theta = Request.PhaseDeg * Math.PI / 180.0 +
                (Request.Handedness == "right" ? 1.0 : -1.0) * 2.0 * Math.PI * turns * u;
            double[] origin = Request.AxisOriginMm;
            double wOffset = Z[vertex] + Request.LengthMm * u;
            double r = Radius[vertex];
            double ru = r * Math.Cos(theta);
            double rv = r * Math.Sin(theta);
            return new Point3d(
                origin[0] + wOffset * AxisW[0] + ru * AxisU[0] + rv * AxisV[0],
                origin[1] + wOffset * AxisW[1] + ru * AxisU[1] + rv * AxisV[1],
                origin[2] + wOffset * AxisW[2] + ru * AxisU[2] + rv * AxisV[2]);
        }

        internal int SampleCount
        {
            get { return Math.Max(4, (int)Math.Ceiling(Request.LengthMm / Request.LeadMm * 96.0) + 1); }
        }
    }

    internal static class Ug11HelicalGrooveSupport
    {
        private const string GrooveAttribute = "M7_NATIVE_HELICAL_GROOVE";
        private const string OpKeyAttribute = "M7_NATIVE_GROOVE_KEY";
        private const string HelperAttribute = "M7_GROOVE_HELPER";
        private const string IndexAttribute = "M7_GROOVE_VERTEX";
        private const string MetaAttribute = "M7_GROOVE_META";
        private const string GrooveMode = "three-guide-helical-groove";
        private const double Tol = 0.001;

        private static double HalfWidth(M7HelicalGrooveRequest r, double radius)
        {
            return r.SpaceWidthMm / 2.0 + (radius - r.ReferenceDiameterMm / 2.0) *
                Math.Tan(r.FlankAngleDeg * Math.PI / 180.0);
        }

        private static double Dot(double[] a, double[] b)
        {
            return a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        }

        private static double[] Cross(double[] a, double[] b)
        {
            return new[] {
                a[1] * b[2] - a[2] * b[1],
                a[2] * b[0] - a[0] * b[2],
                a[0] * b[1] - a[1] * b[0]
            };
        }

        private static double CleanZero(double value)
        {
            return value == 0.0 ? 0.0 : value;
        }

        private static double[] NormalizeVector(double[] v, string field)
        {
            if (v == null || v.Length != 3)
                throw new M2ModelException("INVALID_REQUEST", field + " requires three finite components.");
            double maxAbs = 0.0;
            for (int i = 0; i < 3; i++)
            {
                if (!Read.IsFinite(v[i]))
                    throw new M2ModelException("INVALID_REQUEST", field + " must contain finite numbers.");
                double a = Math.Abs(v[i]);
                if (a > maxAbs) maxAbs = a;
            }
            if (maxAbs == 0.0)
                throw new M2ModelException("INVALID_REQUEST", field + " must be non-zero.");
            double s0 = v[0] / maxAbs;
            double s1 = v[1] / maxAbs;
            double s2 = v[2] / maxAbs;
            double norm = Math.Sqrt(s0 * s0 + s1 * s1 + s2 * s2);
            if (!Read.IsFinite(norm) || norm <= 0.0)
                throw new M2ModelException("INVALID_REQUEST", field + " must be non-zero and finite.");
            return new[] {
                CleanZero(s0 / norm),
                CleanZero(s1 / norm),
                CleanZero(s2 / norm)
            };
        }

        private static bool NearUnit(double[] a, double x, double y, double z)
        {
            double dx = a[0] - x;
            double dy = a[1] - y;
            double dz = a[2] - z;
            return dx * dx + dy * dy + dz * dz <= 1e-24;
        }

        private static void BuildAxisFrame(M7HelicalGrooveRequest r, out double[] u, out double[] v, out double[] w)
        {
            if (r.Axis != null)
            {
                if (r.Axis == "X")
                {
                    w = new[] { 1.0, 0.0, 0.0 };
                    u = new[] { 0.0, 1.0, 0.0 };
                    v = new[] { 0.0, 0.0, 1.0 };
                    return;
                }
                if (r.Axis == "Y")
                {
                    w = new[] { 0.0, 1.0, 0.0 };
                    u = new[] { 0.0, 0.0, 1.0 };
                    v = new[] { 1.0, 0.0, 0.0 };
                    return;
                }
                if (r.Axis == "Z")
                {
                    w = new[] { 0.0, 0.0, 1.0 };
                    u = new[] { 1.0, 0.0, 0.0 };
                    v = new[] { 0.0, 1.0, 0.0 };
                    return;
                }
                throw new M2ModelException("INVALID_REQUEST", "axis must be X, Y or Z.");
            }
            w = NormalizeVector(r.AxisDirection, "axis_direction");
            if (NearUnit(w, 1.0, 0.0, 0.0))
            {
                w = new[] { 1.0, 0.0, 0.0 };
                u = new[] { 0.0, 1.0, 0.0 };
                v = new[] { 0.0, 0.0, 1.0 };
                return;
            }
            if (NearUnit(w, 0.0, 1.0, 0.0))
            {
                w = new[] { 0.0, 1.0, 0.0 };
                u = new[] { 0.0, 0.0, 1.0 };
                v = new[] { 1.0, 0.0, 0.0 };
                return;
            }
            if (NearUnit(w, 0.0, 0.0, 1.0))
            {
                w = new[] { 0.0, 0.0, 1.0 };
                u = new[] { 1.0, 0.0, 0.0 };
                v = new[] { 0.0, 1.0, 0.0 };
                return;
            }
            double[] refAxis = Math.Abs(w[0]) < 0.8 ? new[] { 1.0, 0.0, 0.0 } : new[] { 0.0, 1.0, 0.0 };
            u = NormalizeVector(Cross(w, refAxis), "axis_direction");
            v = Cross(w, u);
        }

        private static void AxialBounds(UFSession uf, Tag tag, double[] origin, double[] u, double[] v, double[] w,
            out double minW, out double maxW)
        {
            double[] negW = new[] { -w[0], -w[1], -w[2] };
            Tag subMin, subMax;
            double[] ptMin = new double[3];
            double[] ptMax = new double[3];
            uf.Modl.AskExtreme(tag, negW, v, u, out subMin, ptMin);
            uf.Modl.AskExtreme(tag, w, u, v, out subMax, ptMax);
            for (int i = 0; i < 3; i++)
            {
                if (!Read.IsFinite(ptMin[i]) || !Read.IsFinite(ptMax[i]))
                    throw new M2ModelException("GEOMETRY_OUT_OF_RANGE", "Target body extreme returned non-finite coordinates.");
            }
            double[] relMin = new[] { ptMin[0] - origin[0], ptMin[1] - origin[1], ptMin[2] - origin[2] };
            double[] relMax = new[] { ptMax[0] - origin[0], ptMax[1] - origin[1], ptMax[2] - origin[2] };
            minW = Dot(relMin, w);
            maxW = Dot(relMax, w);
            if (!Read.IsFinite(minW) || !Read.IsFinite(maxW) || minW > maxW + Tol)
                throw new M2ModelException("GEOMETRY_OUT_OF_RANGE", "Target body axial bounds are invalid.");
            if (minW > maxW)
            {
                double tmp = minW;
                minW = maxW;
                maxW = tmp;
            }
        }

        private static void BodyAxialBounds(UFSession uf, Body target, double[] origin, double[] u, double[] v, double[] w,
            out double minW, out double maxW)
        {
            if (target == null)
                throw new M2ModelException("GEOMETRY_OUT_OF_RANGE", "Target body is required for axial bounds.");
            Face[] faces = target.GetFaces();
            if (faces == null || faces.Length == 0)
                throw new M2ModelException("GEOMETRY_OUT_OF_RANGE", "Target body has no faces for axial bounds.");
            bool found = false;
            minW = 0.0;
            maxW = 0.0;
            for (int i = 0; i < faces.Length; i++)
            {
                Face face = faces[i];
                if (face == null) continue;
                double fMin, fMax;
                AxialBounds(uf, face.Tag, origin, u, v, w, out fMin, out fMax);
                if (!found)
                {
                    minW = fMin;
                    maxW = fMax;
                    found = true;
                }
                else
                {
                    if (fMin < minW) minW = fMin;
                    if (fMax > maxW) maxW = fMax;
                }
            }
            if (!found || !Read.IsFinite(minW) || !Read.IsFinite(maxW) || minW > maxW + Tol)
                throw new M2ModelException("GEOMETRY_OUT_OF_RANGE", "Target body axial bounds are invalid.");
            if (minW > maxW)
            {
                double tmp = minW;
                minW = maxW;
                maxW = tmp;
            }
        }

        internal static M7HelicalGrooveRequest Validate(M7HelicalGrooveRequest r)
        {
            if (r == null || String.IsNullOrWhiteSpace(r.RevisionId) || String.IsNullOrWhiteSpace(r.TargetBodyId))
                throw new M2ModelException("INVALID_REQUEST", "Groove requires revision_id and target_body_id.");
            bool hasAxis = r.Axis != null;
            bool hasDirection = r.AxisDirection != null;
            if (hasAxis == hasDirection)
                throw new M2ModelException("INVALID_REQUEST", "Specify exactly one of axis or axis_direction.");
            string axis = null;
            double[] axisDirection = null;
            if (hasAxis)
            {
                if (r.Axis != "X" && r.Axis != "Y" && r.Axis != "Z")
                    throw new M2ModelException("INVALID_REQUEST", "axis must be X, Y or Z.");
                axis = r.Axis;
            }
            else
            {
                axisDirection = NormalizeVector(r.AxisDirection, "axis_direction");
            }
            if (r.AxisOriginMm == null || r.AxisOriginMm.Length != 3)
                throw new M2ModelException("INVALID_REQUEST", "axis_origin_mm requires three coordinates.");
            foreach (double v in r.AxisOriginMm) Threads.CheckValue(v, "axis_origin_mm", false);
            Threads.CheckValue(r.StartMm, "start_mm", false);
            Threads.CheckValue(r.LengthMm, "length_mm", true);
            Threads.CheckValue(r.LeadMm, "lead_mm", true);
            Threads.CheckValue(r.RootDiameterMm, "root_diameter_mm", true);
            Threads.CheckValue(r.ReferenceDiameterMm, "reference_diameter_mm", true);
            Threads.CheckValue(r.OuterDiameterMm, "outer_diameter_mm", true);
            Threads.CheckValue(r.SpaceWidthMm, "space_width_mm", true);
            Threads.CheckValue(r.FlankAngleDeg, "flank_angle_deg", false);
            Threads.CheckValue(r.PhaseDeg, "phase_deg", false);
            if (r.Handedness != "right" && r.Handedness != "left")
                throw new M2ModelException("INVALID_REQUEST", "handedness must be right or left.");
            if (r.RootDiameterMm >= r.ReferenceDiameterMm || r.ReferenceDiameterMm >= r.OuterDiameterMm ||
                r.FlankAngleDeg < 0 || r.FlankAngleDeg >= 45 || r.PhaseDeg < -360 || r.PhaseDeg > 360 ||
                r.LengthMm / r.LeadMm > 50)
                throw new M2ModelException("INVALID_REQUEST", "Invalid groove diameters, angle, phase or turn count.");
            if (HalfWidth(r, r.RootDiameterMm / 2) <= 0 || 2 * HalfWidth(r, r.OuterDiameterMm / 2) >= r.LeadMm)
                throw new M2ModelException("INVALID_REQUEST", "Groove requires positive root width and outer width below lead.");
            return new M7HelicalGrooveRequest {
                RevisionId = r.RevisionId, TargetBodyId = r.TargetBodyId, Axis = axis,
                AxisDirection = axisDirection == null ? null : (double[])axisDirection.Clone(),
                AxisOriginMm = (double[])r.AxisOriginMm.Clone(), StartMm = r.StartMm, LengthMm = r.LengthMm,
                Handedness = r.Handedness, LeadMm = r.LeadMm, RootDiameterMm = r.RootDiameterMm,
                ReferenceDiameterMm = r.ReferenceDiameterMm, OuterDiameterMm = r.OuterDiameterMm,
                SpaceWidthMm = r.SpaceWidthMm, FlankAngleDeg = r.FlankAngleDeg, PhaseDeg = r.PhaseDeg
            };
        }

        internal static Ug11HelicalGrooveState Select(Part part, UFSession uf, Body target, M7HelicalGrooveRequest r)
        {
            if (!target.IsSolidBody || target.IsOccurrence || target.OwningPart.Tag != part.Tag)
                throw new M2ModelException("TARGET_BODY_UNSUPPORTED", "Groove requires a solid work-part body.");
            if (Threads.Faults(uf, target) != 0)
                throw new M2ModelException("TARGET_BODY_INCONSISTENT", "Groove target has consistency faults.");
            double[] u, v, w;
            BuildAxisFrame(r, out u, out v, out w);
            double root = r.RootDiameterMm / 2, outer = r.OuterDiameterMm / 2;
            double wRoot = HalfWidth(r, root), wOuter = HalfWidth(r, outer);
            double minW, maxW;
            BodyAxialBounds(uf, target, r.AxisOriginMm, u, v, w, out minW, out maxW);
            if (r.StartMm + wOuter < minW || r.StartMm + r.LengthMm - wOuter > maxW)
                throw new M2ModelException("GEOMETRY_OUT_OF_RANGE", "Helical groove travel does not overlap target axial range.");
            return new Ug11HelicalGrooveState {
                Request = r, AxisU = u, AxisV = v, AxisW = w, Radius = new[] { root, root, outer, outer },
                Z = new[] { r.StartMm - wRoot, r.StartMm + wRoot, r.StartMm + wOuter, r.StartMm - wOuter }
            };
        }

        internal static Map Parameters(Ug11HelicalGrooveState t)
        {
            M7HelicalGrooveRequest r = t.Request;
            Map map = new Map {
                { "axis_origin_mm", Read.NumberList(r.AxisOriginMm) },
                { "start_mm", r.StartMm }, { "length_mm", r.LengthMm }, { "handedness", r.Handedness },
                { "lead_mm", r.LeadMm }, { "root_diameter_mm", r.RootDiameterMm },
                { "reference_diameter_mm", r.ReferenceDiameterMm }, { "outer_diameter_mm", r.OuterDiameterMm },
                { "space_width_mm", r.SpaceWidthMm }, { "flank_angle_deg", r.FlankAngleDeg }, { "phase_deg", r.PhaseDeg }
            };
            if (r.Axis != null) map.Add("axis", r.Axis);
            if (r.AxisDirection != null) map.Add("axis_direction", Read.NumberList(r.AxisDirection));
            return map;
        }

        private static Tag MarkHelper(Curve curve, string key, string role, int vertex)
        {
            curve.SetUserAttribute(OpKeyAttribute, -1, key, Update.Option.Now);
            curve.SetUserAttribute(HelperAttribute, -1, role, Update.Option.Now);
            curve.SetUserAttribute(IndexAttribute, -1, vertex.ToString(CultureInfo.InvariantCulture), Update.Option.Now);
            curve.Blank();
            return curve.Tag;
        }

        private static Tag CreateGuide(UFSession uf, Ug11HelicalGrooveState t, int vertex)
        {
            int count = t.SampleCount;
            UFCurve.PtSlopeCrvatr[] points = new UFCurve.PtSlopeCrvatr[count];
            double[] parameters = new double[count];
            for (int i = 0; i < count; i++)
            {
                parameters[i] = (double)i / (count - 1);
                Point3d p = t.Point(vertex, parameters[i]);
                points[i] = new UFCurve.PtSlopeCrvatr {
                    point = new[] { p.X, p.Y, p.Z }, slope_type = -1, slope = new double[3],
                    crvatr_type = -1, crvatr = new double[3]
                };
            }
            Tag tag;
            uf.Curve.CreateSplineThruPts(3, 0, count, points, parameters, 1, out tag);
            return MarkHelper((Spline)NXObjectManager.Get(tag), t.Key, "guide", vertex);
        }

        internal static Feature Create(Part part, UFSession uf, Body target, Ug11HelicalGrooveState t)
        {
            t.Key = "groove_" + Guid.NewGuid().ToString("N");
            Tag[] lines = new Tag[4];
            for (int i = 0; i < 4; i++)
                lines[i] = MarkHelper(part.Curves.CreateLine(t.Point(i, 0), t.Point((i + 1) % 4, 0)),
                    t.Key, "section", i);
            Tag[][] guides = new Tag[3][];
            for (int i = 0; i < 3; i++) guides[i] = new[] { CreateGuide(uf, t, i) };
            StringList guide = Threads.Strings(guides), section = Threads.Strings(lines), spine = Threads.Strings();
            MethodList orientation = new MethodList { method = 4, value = new double[3], s_curve = new[] { Threads.Strings() } };
            MethodList scaling = new MethodList { method = 1, value = new[] { 1.0, 0, 0 }, s_curve = new[] { Threads.Strings() } };
            int alignment = 1, interpolation = 2, bodyType = 1;
            Tag output;
            uf.Modl.CreateSweep(ref guide, ref section, ref spine, ref orientation, ref scaling,
                ref alignment, ref interpolation, ref bodyType, FeatureSigns.Nullsign, new[] { Tol, 0.05, Tol }, out output);
            Body cutter = NXObjectManager.Get(output) as Body;
            if (cutter == null || !cutter.IsSolidBody || cutter.Tag == target.Tag)
                throw new M2ModelException("SWEEP_BODY_MISMATCH", "Sweep did not create an independent solid.");
            Tag[] features;
            uf.Modl.AskBodyFeats(cutter.Tag, out features);
            Feature sweep = null;
            foreach (Tag tag in features)
            {
                Feature f = (Feature)NXObjectManager.Get(tag);
                if (f.FeatureType != "SKIN") continue;
                if (sweep != null) throw new M2ModelException("AMBIGUOUS_SWEEP", "Multiple cutter sweeps.");
                sweep = f;
            }
            if (sweep == null) throw new M2ModelException("SWEEP_HISTORY_MISSING", "Cutter has no SKIN feature.");
            sweep.SetUserAttribute(OpKeyAttribute, -1, t.Key, Update.Option.Now);
            sweep.SetUserAttribute(Threads.SweepAttribute, -1, "three-guide-trapezoidal", Update.Option.Now);
            Tag boolean;
            uf.Modl.SubtractBodiesWithRetainedOptions(target.Tag, cutter.Tag, false, false, out boolean);
            Feature cut = (Feature)NXObjectManager.Get(boolean);
            cut.SetUserAttribute(OpKeyAttribute, -1, t.Key, Update.Option.Now);
            cut.SetUserAttribute(Threads.BooleanAttribute, -1, GrooveMode, Update.Option.Now);
            cut.SetUserAttribute(GrooveAttribute, -1, GrooveMode, Update.Option.Now);
            cut.SetUserAttribute(MetaAttribute, -1, M2Json.CanonicalText(Parameters(t)), Update.Option.Now);
            return cut;
        }

        // Sample the live spline at the original uniform interpolation parameters.
        // Matching every signed phase and axial coordinate verifies lead, hand and span.
        private static bool GuideMatches(UFSession uf, Spline spline, Ug11HelicalGrooveState t, int vertex)
        {
            IntPtr eval;
            uf.Eval.Initialize(spline.Tag, out eval);
            try
            {
                double[] limits = new double[2], p = new double[3], derivative = new double[3];
                uf.Eval.AskLimits(eval, limits);
                int count = t.SampleCount;
                for (int i = 0; i < count; i++)
                {
                    double u = (double)i / (count - 1);
                    uf.Eval.Evaluate(eval, 1, limits[0] + (limits[1] - limits[0]) * u, p, derivative);
                    if (!Threads.Near(new Point3d(p[0], p[1], p[2]), t.Point(vertex, u))) return false;
                    double[] origin = t.Request.AxisOriginMm;
                    double[] rel = new[] { p[0] - origin[0], p[1] - origin[1], p[2] - origin[2] };
                    double rx = Dot(rel, t.AxisU);
                    double ry = Dot(rel, t.AxisV);
                    double dx = Dot(derivative, t.AxisU);
                    double dy = Dot(derivative, t.AxisV);
                    double dz = Dot(derivative, t.AxisW);
                    double cross = rx * dy - ry * dx;
                    if (dz <= 0 || (t.Request.Handedness == "right" ? cross <= 0 : cross >= 0))
                        return false;
                }
                return true;
            }
            finally { uf.Eval.Free(eval); }
        }

        private static void RequireDefinition(bool ok, string reason)
        {
            if (!ok) throw new M2ModelException("GROOVE_DEFINITION_MISMATCH", reason);
        }

        private static Map ReadSweep(UFSession uf, Feature sweep)
        {
            StringList guides, section, spine;
            MethodList orientation, scaling;
            int alignment, interpolation, bodyType;
            double[] tol = new double[3];
            uf.Modl.AskSweep(sweep.Tag, out guides, out section, out spine, out orientation, out scaling,
                out alignment, out interpolation, out bodyType, tol);
            // UG11 replaces raw curve IDs with Section IDs on reopen and reports 0 for
            // interpolation, orientation and scaling on a 3-guide sweep.
            RequireDefinition(guides.num == 3 && section.num == 1 && spine.num == 0 && bodyType == 1 &&
                alignment == 1 && interpolation == 0 && orientation.method == 0 && scaling.method == 0 &&
                Math.Abs(tol[0] - Tol) < 1e-9 && Math.Abs(tol[1] - 0.05) < 1e-9 && Math.Abs(tol[2] - Tol) < 1e-9,
                "Groove sweep settings changed.");
            return new Map {
                { "journal_id", Read.RequiredJournalId(sweep, "groove sweep") }, { "feature_type", sweep.FeatureType },
                { "guide_count", guides.num }, { "section_count", section.num }, { "body_type", bodyType },
                { "alignment", alignment }, { "interpolation", interpolation }, { "orientation", orientation.method },
                { "scaling", scaling.method }, { "tolerances", Read.NumberList(tol) }
            };
        }

        private static Map ReadCut(UFSession uf, Feature cut, string key, Body target)
        {
            FeatureSigns sign; Tag blank, tool; bool retainTarget, retainTool;
            uf.Modl.AskBooleanWithRetainedOptions(cut.Tag, out sign, out blank, out tool, out retainTarget, out retainTool);
            RequireDefinition(sign == FeatureSigns.Negative && !retainTarget && !retainTool &&
                (target == null || blank == target.Tag), "Groove subtraction target, sign or retention changed.");
            Feature sweep = null;
            List<object> parents = new List<object>();
            foreach (Feature parent in cut.GetParents())
            {
                parents.Add(Read.RequiredJournalId(parent, "groove parent"));
                if (parent.FeatureType == "SKIN" && Read.ReadStringAttribute(parent, OpKeyAttribute) == key)
                    sweep = parent;
            }
            RequireDefinition(sweep != null && Read.ReadStringAttribute(sweep, Threads.SweepAttribute) == "three-guide-trapezoidal" &&
                sweep.GetFeatureErrorMessages().Length == 0, "Groove is missing its parent SKIN sweep.");
            Map definition = new Map {
                { "feature_type", cut.FeatureType }, { "parent_ids", parents },
                { "feature_errors", new List<object>(cut.GetFeatureErrorMessages()) },
                { "tool_body_id", tool == Tag.Null ? null : Read.RequiredJournalId((NXObject)NXObjectManager.Get(tool), "groove tool") },
                { "journal_id", Read.RequiredJournalId(cut, "groove subtraction") },
                { "target_body_id", Read.RequiredJournalId((Body)NXObjectManager.Get(blank), "groove target") },
                { "boolean_sign", sign.ToString() }, { "retain_target", retainTarget }, { "retain_tool", retainTool }
            };
            Map sweepDefinition = ReadSweep(uf, sweep);
            return new Map {
                { "native_definition", definition }, { "sweep_id", sweepDefinition["journal_id"] },
                { "sweep", sweepDefinition }, { "metadata", Read.ReadStringAttribute(cut, MetaAttribute) }
            };
        }

        private static Map ReadHelper(UFSession uf, Curve curve, string role, int i, Ug11HelicalGrooveState expected)
        {
            RequireDefinition(curve.IsBlanked, "Groove helper is visible.");
            if (role == "section")
            {
                Line line = curve as Line;
                RequireDefinition(line != null && i >= 0 && i < 4, "Invalid groove section line.");
                Point3d a = line.StartPoint, b = line.EndPoint;
                // Both endpoints fix each flank slope as well as the root and outer flats.
                RequireDefinition(expected == null || (Threads.Near(a, expected.Point(i, 0)) &&
                    Threads.Near(b, expected.Point((i + 1) % 4, 0))), "Groove section differs at vertex " + i);
                return new Map { { "start", new[] { a.X, a.Y, a.Z } }, { "end", new[] { b.X, b.Y, b.Z } } };
            }
            Spline spline = curve as Spline;
            RequireDefinition(role == "guide" && spline != null && i >= 0 && i < 3, "Invalid groove guide.");
            UFCurve.Spline data;
            uf.Curve.AskSplineData(spline.Tag, out data);
            RequireDefinition(data.order == 4 && (expected == null || GuideMatches(uf, spline, expected, i)),
                "Groove helix differs at guide " + i);
            List<double> poles = new List<double>(data.poles.Length);
            foreach (double value in data.poles) poles.Add(value);
            return new Map {
                { "order", data.order }, { "pole_count", data.num_poles }, { "rational", data.is_rational },
                { "poles", poles }, { "knots", data.knots }, { "start", data.start_param }, { "end", data.end_param }
            };
        }

        internal static Ug11GrooveBaseline CaptureGrooveBaseline(Part part, UFSession uf)
        {
            return CaptureGrooveBaseline(part, uf, null, null);
        }

        internal static Ug11GrooveBaseline CaptureGrooveBaseline(Part part, UFSession uf, Ug11HelicalGrooveState expected, Body target)
        {
            Ug11GrooveBaseline baseline = new Ug11GrooveBaseline();
            var definitions = baseline.PersistentDefinitions;
            foreach (Feature f in part.Features.GetFeatures())
            {
                if (!f.HasUserAttribute(GrooveAttribute, NXObject.AttributeType.String, -1)) continue;
                string key = Read.ReadStringAttribute(f, OpKeyAttribute);
                RequireDefinition(f.FeatureType == "META" && f.GetFeatureErrorMessages().Length == 0 &&
                    Read.ReadStringAttribute(f, GrooveAttribute) == GrooveMode &&
                    Read.ReadStringAttribute(f, Threads.BooleanAttribute) == GrooveMode &&
                    !String.IsNullOrEmpty(key), "Invalid native groove subtraction.");
                Map record = ReadCut(uf, f, key, expected != null && key == expected.Key ? target : null);
                if (expected != null && key == expected.Key)
                    RequireDefinition((string)record["metadata"] == M2Json.CanonicalText(Parameters(expected)),
                        "Groove parameters changed.");
                record.Add("helpers", new Map());
                definitions.Add(key, record);
            }
            foreach (Curve curve in part.Curves.ToArray())
            {
                if (!curve.HasUserAttribute(OpKeyAttribute, NXObject.AttributeType.String, -1)) continue;
                string key = Read.ReadStringAttribute(curve, OpKeyAttribute);
                string role = Read.ReadStringAttribute(curve, HelperAttribute);
                int i = Int32.Parse(Read.ReadStringAttribute(curve, IndexAttribute), CultureInfo.InvariantCulture);
                RequireDefinition(definitions.ContainsKey(key), "Orphan groove helper.");
                Map helpers = (Map)definitions[key]["helpers"];
                helpers.Add(role + i, ReadHelper(uf, curve, role, i, expected != null && key == expected.Key ? expected : null));
                if (expected != null && key == expected.Key && role == "guide")
                    baseline.GuideGeometry[i] = new Map {
                        { "guide_id", Read.RequiredJournalId(curve, "groove guide") },
                        { "interpolation_points_match_request", true }, { "point_count", expected.SampleCount }
                    };
            }
            foreach (Map record in definitions.Values)
                RequireDefinition(((Map)record["helpers"]).Count == 7, "Incomplete groove section or guides.");
            return baseline;
        }

        internal static bool GrooveDefinitionsEqual(Ug11GrooveBaseline before, Ug11GrooveBaseline after)
        {
            if (before.PersistentDefinitions.Count != after.PersistentDefinitions.Count) return false;
            foreach (var pair in before.PersistentDefinitions)
            {
                Map current;
                if (!after.PersistentDefinitions.TryGetValue(pair.Key, out current) ||
                    M2Json.CanonicalText(pair.Value) != M2Json.CanonicalText(current)) return false;
            }
            return true;
        }
    }
}
#endif
