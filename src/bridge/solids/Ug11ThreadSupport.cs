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

namespace M2NxBridge
{
    internal sealed class Ug11ThreadBaseline
    {
        internal SortedDictionary<string, Dictionary<string, object>> PersistentDefinitions =
            new SortedDictionary<string, Map>(StringComparer.Ordinal);
    }

    internal sealed class Ug11ThreadState
    {
        internal M2ModelBinding Binding;
        internal M7ThreadRequest Request;
        internal bool Consumed;
        internal string Key;
        internal double[] AxisU, AxisV, AxisW;
        internal double LeadIn, StartInset, EndInset, ZLow, ZHigh, WOut, SweepLength;
        internal double[] Z, Radius;
        internal Map Selection, OutputGeometry;
        internal Ug11ThreadBaseline Before, After;

        // Z is origin-relative along AxisW. (AxisU, AxisV, AxisW) is a unit right-handed frame.
        internal Point3d Point(int vertex, double u)
        {
            double theta = (Request.Handedness == "right" ? 1 : -1) *
                2 * Math.PI * (SweepLength / Request.PitchMm) * u;
            double cos = Math.Cos(theta);
            double sin = Math.Sin(theta);
            double axial = Z[vertex] + SweepLength * u;
            double radius = Radius[vertex];
            double[] origin = Request.AxisOriginMm;
            return new Point3d(
                origin[0] + axial * AxisW[0] + radius * (cos * AxisU[0] + sin * AxisV[0]),
                origin[1] + axial * AxisW[1] + radius * (cos * AxisU[1] + sin * AxisV[1]),
                origin[2] + axial * AxisW[2] + radius * (cos * AxisU[2] + sin * AxisV[2]));
        }

        internal int SampleCount
        {
            get { return Math.Max(4, (int)Math.Ceiling(SweepLength / Request.PitchMm * 48) + 1); }
        }
    }

    internal static class Ug11ThreadSupport
    {
        internal const string ThreadAttribute = "M7_NATIVE_EXTERNAL_THREAD";
        internal const string SweepAttribute = "M7_NATIVE_HELICAL_SWEEP";
        internal const string BooleanAttribute = "M7_NATIVE_HELICAL_BOOLEAN";
        internal const string HelperAttribute = "M7_NATIVE_HELICAL_HELPER";
        internal const string OpKeyAttribute = "M7_NATIVE_THREAD_KEY";
        private const string IndexAttribute = "M7_THREAD_VERTEX";
        private const string MetaAttribute = "M7_THREAD_META";
        private const string ThreadMode = "external-single-start-60-degree";
        private const double Tol = 0.001;
        private static readonly double Tan30 = 1.0 / Math.Sqrt(3.0);

        internal static M7ThreadRequest Validate(M7ThreadRequest r)
        {
            if (r == null || String.IsNullOrWhiteSpace(r.RevisionId) || String.IsNullOrWhiteSpace(r.TargetBodyId))
                throw new M2ModelException("INVALID_REQUEST", "Thread requires revision_id and target_body_id.");
            bool hasAxis = r.Axis != null;
            bool hasDirection = r.AxisDirection != null;
            if (hasAxis == hasDirection)
                throw new M2ModelException("INVALID_REQUEST", "Provide exactly one of axis or axis_direction.");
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
                axisDirection = NormalizeDirection(r.AxisDirection, "axis_direction");
            }
            if (r.AxisOriginMm == null || r.AxisOriginMm.Length != 3)
                throw new M2ModelException("INVALID_REQUEST", "axis_origin_mm requires three coordinates.");
            foreach (double v in r.AxisOriginMm) CheckValue(v, "axis_origin_mm", false);
            CheckValue(r.StartMm, "start_mm", false);
            CheckValue(r.LengthMm, "length_mm", true);
            CheckValue(r.MajorDiameterMm, "major_diameter_mm", true);
            CheckValue(r.MinorDiameterMm, "minor_diameter_mm", true);
            CheckValue(r.PitchMm, "pitch_mm", true);
            if (r.Handedness != "right" && r.Handedness != "left")
                throw new M2ModelException("INVALID_REQUEST", "handedness must be right or left.");
            if (r.Direction != "positive" && r.Direction != "negative")
                throw new M2ModelException("INVALID_REQUEST", "direction must be positive or negative.");
            if (r.MinorDiameterMm >= r.MajorDiameterMm || r.LengthMm / r.PitchMm > 500)
                throw new M2ModelException("INVALID_REQUEST", "Thread requires major > minor and at most 500 turns.");
            if ((r.MajorDiameterMm - r.MinorDiameterMm) * Tan30 >= 0.96 * r.PitchMm)
                throw new M2ModelException("INVALID_REQUEST", "Adjacent 60-degree thread turns overlap.");
            return new M7ThreadRequest {
                RevisionId = r.RevisionId, TargetBodyId = r.TargetBodyId, Axis = axis,
                AxisDirection = axisDirection == null ? null : (double[])axisDirection.Clone(),
                AxisOriginMm = (double[])r.AxisOriginMm.Clone(), StartMm = r.StartMm, LengthMm = r.LengthMm,
                Direction = r.Direction, Handedness = r.Handedness, MajorDiameterMm = r.MajorDiameterMm,
                MinorDiameterMm = r.MinorDiameterMm, PitchMm = r.PitchMm
            };
        }

        private static double Dot(double[] a, double[] b)
        {
            return a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        }

        private static double[] Sub(double[] a, double[] b)
        {
            return new double[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };
        }

        private static double[] Cross(double[] a, double[] b)
        {
            return new double[] {
                a[1] * b[2] - a[2] * b[1],
                a[2] * b[0] - a[0] * b[2],
                a[0] * b[1] - a[1] * b[0]
            };
        }

        private static double Norm(double[] v)
        {
            return Math.Sqrt(Dot(v, v));
        }

        private static double CleanZero(double value)
        {
            return value == 0.0 ? 0.0 : value;
        }

        private static double[] NormalizeDirection(double[] raw, string field)
        {
            if (raw == null || raw.Length != 3)
                throw new M2ModelException("INVALID_REQUEST", field + " requires three coordinates.");
            double maxAbs = 0.0;
            for (int i = 0; i < 3; i++)
            {
                if (!Read.IsFinite(raw[i]))
                    throw new M2ModelException("INVALID_REQUEST", field + " must be finite and non-zero.");
                double abs = Math.Abs(raw[i]);
                if (abs > maxAbs) maxAbs = abs;
            }
            if (maxAbs <= 0.0)
                throw new M2ModelException("INVALID_REQUEST", field + " must be finite and non-zero.");
            double sx = raw[0] / maxAbs;
            double sy = raw[1] / maxAbs;
            double sz = raw[2] / maxAbs;
            double scaledNorm = Math.Sqrt(sx * sx + sy * sy + sz * sz);
            if (!Read.IsFinite(scaledNorm) || scaledNorm <= 0.0)
                throw new M2ModelException("INVALID_REQUEST", field + " must be finite and non-zero.");
            return new double[] {
                CleanZero(sx / scaledNorm),
                CleanZero(sy / scaledNorm),
                CleanZero(sz / scaledNorm)
            };
        }

        private static bool NearUnit(double[] w, double x, double y, double z)
        {
            double dx = w[0] - x;
            double dy = w[1] - y;
            double dz = w[2] - z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz) <= 1e-12;
        }

        internal static void BuildAxisFrame(string axis, double[] axisDirection,
            out double[] u, out double[] v, out double[] w)
        {
            bool hasAxis = axis != null;
            bool hasDirection = axisDirection != null;
            if (hasAxis == hasDirection)
                throw new M2ModelException("INVALID_REQUEST", "Provide exactly one of axis or axis_direction.");
            if (hasAxis)
            {
                if (axis == "X")
                {
                    w = new double[] { 1.0, 0.0, 0.0 };
                    u = new double[] { 0.0, 1.0, 0.0 };
                    v = new double[] { 0.0, 0.0, 1.0 };
                    return;
                }
                if (axis == "Y")
                {
                    w = new double[] { 0.0, 1.0, 0.0 };
                    u = new double[] { 0.0, 0.0, 1.0 };
                    v = new double[] { 1.0, 0.0, 0.0 };
                    return;
                }
                if (axis == "Z")
                {
                    w = new double[] { 0.0, 0.0, 1.0 };
                    u = new double[] { 1.0, 0.0, 0.0 };
                    v = new double[] { 0.0, 1.0, 0.0 };
                    return;
                }
                throw new M2ModelException("INVALID_REQUEST", "axis must be X, Y or Z.");
            }
            w = NormalizeDirection(axisDirection, "axis_direction");
            if (NearUnit(w, 1.0, 0.0, 0.0))
            {
                w = new double[] { 1.0, 0.0, 0.0 };
                u = new double[] { 0.0, 1.0, 0.0 };
                v = new double[] { 0.0, 0.0, 1.0 };
                return;
            }
            if (NearUnit(w, 0.0, 1.0, 0.0))
            {
                w = new double[] { 0.0, 1.0, 0.0 };
                u = new double[] { 0.0, 0.0, 1.0 };
                v = new double[] { 1.0, 0.0, 0.0 };
                return;
            }
            if (NearUnit(w, 0.0, 0.0, 1.0))
            {
                w = new double[] { 0.0, 0.0, 1.0 };
                u = new double[] { 1.0, 0.0, 0.0 };
                v = new double[] { 0.0, 1.0, 0.0 };
                return;
            }
            double[] refAxis = Math.Abs(w[0]) < 0.8
                ? new double[] { 1.0, 0.0, 0.0 }
                : new double[] { 0.0, 1.0, 0.0 };
            u = NormalizeDirection(Cross(w, refAxis), "axis_direction");
            v = Cross(w, u);
        }

        private static void AxialBounds(UFSession uf, Tag tag, double[] origin,
            double[] u, double[] v, double[] w, out double minW, out double maxW)
        {
            Tag maxEntity, minEntity;
            double[] maxPt = new double[3];
            double[] minPt = new double[3];
            double[] negW = new double[] { -w[0], -w[1], -w[2] };
            uf.Modl.AskExtreme(tag, w, u, v, out maxEntity, maxPt);
            uf.Modl.AskExtreme(tag, negW, v, u, out minEntity, minPt);
            for (int i = 0; i < 3; i++)
            {
                if (!Read.IsFinite(minPt[i]) || !Read.IsFinite(maxPt[i]))
                    throw new M2ModelException("MODEL_READ_FAILED", "Non-finite extreme coordinates along thread axis.");
            }
            minW = Dot(Sub(minPt, origin), w);
            maxW = Dot(Sub(maxPt, origin), w);
            if (!Read.IsFinite(minW) || !Read.IsFinite(maxW) || minW > maxW + Tol)
                throw new M2ModelException("MODEL_READ_FAILED", "Non-finite or invalid axial bounds along thread axis.");
            if (minW > maxW)
            {
                double tmp = minW;
                minW = maxW;
                maxW = tmp;
            }
        }

        private static void BodyAxialBounds(UFSession uf, Body target, double[] origin,
            double[] u, double[] v, double[] w, out double minW, out double maxW)
        {
            if (target == null)
                throw new M2ModelException("MODEL_READ_FAILED", "Target body is required for axial bounds.");
            Face[] faces = target.GetFaces();
            if (faces == null || faces.Length == 0)
                throw new M2ModelException("MODEL_READ_FAILED", "Target body has no faces for axial bounds.");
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
                throw new M2ModelException("MODEL_READ_FAILED", "Non-finite or empty axial bounds along thread axis.");
            if (minW > maxW)
            {
                double tmp = minW;
                minW = maxW;
                maxW = tmp;
            }
        }

        internal static void CheckValue(double v, string field, bool positive)
        {
            if (!Read.IsFinite(v) || Math.Abs(v) > 1000000 || (positive && v <= 0))
                throw new M2ModelException("INVALID_REQUEST", field + " must be finite and " +
                    (positive ? "in (0, 1000000]." : "within +/-1000000."));
        }

        internal static int Faults(UFSession uf, Body body)
        {
            int count; int[] types; Tag[] tags;
            uf.Modl.AskBodyConsistency(body.Tag, out count, out types, out tags);
            return count;
        }

        internal static double[] ExactBox(UFSession uf, Tag tag)
        {
            double[] corner = new double[3], lengths = new double[3];
            double[,] directions = new double[3, 3];
            uf.Modl.AskBoundingBoxExact(tag, Tag.Null, corner, directions, lengths);
            double[] box = { corner[0], corner[1], corner[2], corner[0], corner[1], corner[2] };
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                {
                    double d = directions[i, j] * lengths[i];
                    box[d < 0 ? j : j + 3] += d;
                }
            return box;
        }

        private static bool Adjacent(Face a, Face b)
        {
            HashSet<Tag> edges = new HashSet<Tag>();
            foreach (Edge edge in a.GetEdges()) edges.Add(edge.Tag);
            foreach (Edge edge in b.GetEdges()) if (edges.Contains(edge.Tag)) return true;
            return false;
        }

        internal static Ug11ThreadState Select(Part part, UFSession uf, Body target, M7ThreadRequest r)
        {
            if (!target.IsSolidBody || target.IsOccurrence || target.OwningPart.Tag != part.Tag)
                throw new M2ModelException("TARGET_BODY_UNSUPPORTED", "Thread requires a solid work-part body.");
            if (Faults(uf, target) != 0)
                throw new M2ModelException("TARGET_BODY_INCONSISTENT", "Thread target has consistency faults.");

            double[] u, v, w;
            BuildAxisFrame(r.Axis, r.AxisDirection, out u, out v, out w);
            double[] origin = r.AxisOriginMm;
            bool positive = r.Direction == "positive";
            double start = r.StartMm;
            double end = start + (positive ? r.LengthMm : -r.LengthMm);
            double low = Math.Min(start, end), high = Math.Max(start, end);
            List<Face> cylinders = new List<Face>(), caps = new List<Face>(), cones = new List<Face>();
            double startNormal = 0;
            foreach (Face face in target.GetFaces())
            {
                int type, sense; double radius, angle;
                double[] p = new double[3], d = new double[3], box = new double[6];
                uf.Modl.AskFaceData(face.Tag, out type, p, d, box, out radius, out angle, out sense);
                double norm = Norm(d);
                double dotDW = Dot(d, w);
                if (norm < 1e-12 || Math.Abs(dotDW / norm) < 0.999999) continue;
                double[] rel = Sub(p, origin);
                double axialP = Dot(rel, w);
                if (type == UFConstants.UF_MODL_PLANAR_FACE && Math.Abs(axialP - start) <= Tol)
                {
                    caps.Add(face);
                    double sign = sense < 0 ? -1.0 : 1.0;
                    startNormal = (dotDW / norm) * sign;
                }
                double[] perp = new double[] {
                    rel[0] - axialP * w[0],
                    rel[1] - axialP * w[1],
                    rel[2] - axialP * w[2]
                };
                if (Norm(perp) > Tol) continue;
                if (type == UFConstants.UF_MODL_CONICAL_FACE) cones.Add(face);
                if (type == UFConstants.UF_MODL_CYLINDRICAL_FACE && Math.Abs(2 * radius - r.MajorDiameterMm) <= Tol)
                {
                    double faceMin, faceMax;
                    AxialBounds(uf, face.Tag, origin, u, v, w, out faceMin, out faceMax);
                    if (low < faceMax + Tol && high > faceMin - Tol)
                        cylinders.Add(face);
                }
            }
            if (cylinders.Count != 1 || caps.Count != 1)
                throw new M2ModelException("AMBIGUOUS_THREAD_FACES", "Expected one coaxial cylinder and one planar start face.");
            double bodyMin, bodyMax;
            BodyAxialBounds(uf, target, origin, u, v, w, out bodyMin, out bodyMax);
            if (low < bodyMin - Tol || high > bodyMax + Tol)
                throw new M2ModelException("GEOMETRY_OUT_OF_RANGE", "Thread extends outside the target.");
            double min, max;
            AxialBounds(uf, cylinders[0].Tag, origin, u, v, w, out min, out max);
            bool covers = low >= min - Tol && high <= max + Tol;
            Face lead = null;
            if (!covers)
            {
                if (end < min - Tol || end > max + Tol)
                    throw new M2ModelException("THREAD_COVERAGE_MISMATCH", "Thread far end is outside the cylinder.");
                double boundary = positive ? min : max;
                cones.RemoveAll(delegate(Face cone) {
                    double coneMin, coneMax;
                    AxialBounds(uf, cone.Tag, origin, u, v, w, out coneMin, out coneMax);
                    return Math.Abs(coneMin - Math.Min(start, boundary)) > Tol ||
                        Math.Abs(coneMax - Math.Max(start, boundary)) > Tol ||
                        !Adjacent(cone, caps[0]) || !Adjacent(cone, cylinders[0]);
                });
                if (cones.Count != 1)
                    throw new M2ModelException("THREAD_COVERAGE_MISMATCH", "Expected one conical lead joining cap and cylinder.");
                lead = cones[0];
            }

            bool openStart = (r.Direction == "negative" && start >= bodyMax - Tol) ||
                (r.Direction == "positive" && start <= bodyMin + Tol);
            bool openEnd = (r.Direction == "positive" && end >= bodyMax - Tol) ||
                (r.Direction == "negative" && end <= bodyMin + Tol);
            Ug11ThreadState t = new Ug11ThreadState { Request = r, AxisU = u, AxisV = v, AxisW = w };
            SetProfile(t, start, end, openStart, openEnd);
            double originOffset = Dot(origin, w);
            t.Selection = new Map {
                { "cylindrical_face_id", Read.RequiredJournalId(cylinders[0], "thread cylinder") },
                { "start_face_id", Read.RequiredJournalId(caps[0], "thread start") },
                { "native_reverse_thread_direction", (positive ? 1 : -1) * startNormal > 0 },
                { "axial_coverage", new Map {
                    { "start_coordinate_mm", start + originOffset }, { "end_coordinate_mm", end + originOffset },
                    { "cylinder_axial_min_mm", min + originOffset }, { "cylinder_axial_max_mm", max + originOffset },
                    { "cylinder_covers_full_interval", covers },
                    { "conical_start_lead_id", lead == null ? null : Read.RequiredJournalId(lead, "thread lead") }
                } }
            };
            return t;
        }

        private static void SetProfile(Ug11ThreadState t, double start, double end, bool openStart, bool openEnd)
        {
            M7ThreadRequest r = t.Request;
            double pitch = r.PitchMm, rMin = r.MinorDiameterMm / 2, rMaj = r.MajorDiameterMm / 2;
            double deltaW = 2 * (rMaj - rMin) * Tan30;
            double wMaj = 0.875 * pitch, wRoot = wMaj - deltaW;
            if (wRoot < 0.05 * pitch)
            {
                wRoot = 0.5 * (pitch - deltaW);
                wMaj = deltaW + wRoot;
            }
            double drOut = Math.Min(0.05 * pitch, 0.4 * (pitch - wMaj) / (2 * Tan30));
            double rOut = rMaj + drOut, wOut = wMaj + 2 * drOut * Tan30;
            double leadIn = openStart ? 0.5 * pitch : 0.0;
            double startInset = openStart ? 0.0 : (wOut / 2.0);
            double endInset = openEnd ? 0.0 : (wOut / 2.0);
            double zLow, zHigh;
            if (r.Direction == "positive")
            {
                zLow = start - leadIn + startInset;
                zHigh = end - endInset;
            }
            else
            {
                zLow = end + endInset;
                zHigh = start + leadIn - startInset;
            }
            if (zHigh - zLow <= 1e-3)
                throw new M2ModelException("THREAD_COVERAGE_MISMATCH",
                    "thread length is too short to keep cutter inside non-open axial bounds");
            t.LeadIn = leadIn;
            t.StartInset = startInset;
            t.EndInset = endInset;
            t.ZLow = zLow;
            t.ZHigh = zHigh;
            t.WOut = wOut;
            t.Z = new[] { zLow - wRoot / 2, zLow + wRoot / 2, zLow + wOut / 2, zLow - wOut / 2 };
            t.Radius = new[] { rMin, rMin, rOut, rOut };
            t.SweepLength = zHigh - zLow;
        }

        internal static Map Parameters(Ug11ThreadState t)
        {
            M7ThreadRequest r = t.Request;
            Map map = new Map();
            if (r.Axis != null)
                map.Add("axis", r.Axis);
            if (r.AxisDirection != null)
                map.Add("axis_direction", Read.NumberList(r.AxisDirection));
            map.Add("axis_origin_mm", Read.NumberList(r.AxisOriginMm));
            map.Add("start_mm", r.StartMm);
            map.Add("length_mm", r.LengthMm);
            map.Add("direction", r.Direction);
            map.Add("major_diameter_mm", r.MajorDiameterMm);
            map.Add("minor_diameter_mm", r.MinorDiameterMm);
            map.Add("pitch_mm", r.PitchMm);
            map.Add("handedness", r.Handedness);
            map.Add("lead_in_mm", t.LeadIn);
            map.Add("start_inset_mm", t.StartInset);
            map.Add("end_inset_mm", t.EndInset);
            map.Add("sweep_length_mm", t.SweepLength);
            double originOffset = Dot(r.AxisOriginMm, t.AxisW);
            map.Add("actual_cut_span_mm", Read.NumberList(new[] { originOffset + t.ZLow - t.WOut / 2.0, originOffset + t.ZHigh + t.WOut / 2.0 }));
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

        private static Tag CreateGuide(UFSession uf, Ug11ThreadState t, int vertex)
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

        internal static StringList Strings(params Tag[][] groups)
        {
            int n = groups.Length;
            StringList result = new StringList { num = n, _string = new int[n], dir = new int[n] };
            List<Tag> ids = new List<Tag>();
            for (int i = 0; i < n; i++)
            {
                result._string[i] = groups[i].Length;
                result.dir[i] = 1;
                ids.AddRange(groups[i]);
            }
            result.id = ids.ToArray();
            return result;
        }

        internal static Feature Create(Part part, UFSession uf, Body target, Ug11ThreadState t)
        {
            t.Key = "thread_" + Guid.NewGuid().ToString("N");
            Tag[] lines = new Tag[4];
            for (int i = 0; i < 4; i++)
                lines[i] = MarkHelper(part.Curves.CreateLine(t.Point(i, 0), t.Point((i + 1) % 4, 0)),
                    t.Key, "section", i);
            Tag[][] guides = new Tag[3][];
            for (int i = 0; i < 3; i++) guides[i] = new[] { CreateGuide(uf, t, i) };
            StringList guide = Strings(guides), section = Strings(lines), spine = Strings();
            MethodList orientation = new MethodList { method = 4, value = new double[3], s_curve = new[] { Strings() } };
            MethodList scaling = new MethodList { method = 1, value = new[] { 1.0, 0, 0 }, s_curve = new[] { Strings() } };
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
            sweep.SetUserAttribute(SweepAttribute, -1, "three-guide-trapezoidal", Update.Option.Now);
            Tag boolean;
            uf.Modl.SubtractBodiesWithRetainedOptions(target.Tag, cutter.Tag, false, false, out boolean);
            Feature cut = (Feature)NXObjectManager.Get(boolean);
            cut.SetUserAttribute(OpKeyAttribute, -1, t.Key, Update.Option.Now);
            cut.SetUserAttribute(BooleanAttribute, -1, "three-guide-external-thread", Update.Option.Now);
            cut.SetUserAttribute(ThreadAttribute, -1, ThreadMode, Update.Option.Now);
            cut.SetUserAttribute(MetaAttribute, -1, M2Json.CanonicalText(Parameters(t)), Update.Option.Now);
            return cut;
        }

        internal static bool Near(Point3d a, Point3d b)
        {
            return Math.Abs(a.X - b.X) <= 1e-6 && Math.Abs(a.Y - b.Y) <= 1e-6 && Math.Abs(a.Z - b.Z) <= 1e-6;
        }

        // Sample the live spline at the original uniform interpolation parameters.
        // Matching every signed phase and axial coordinate verifies pitch, hand and span.
        private static bool GuideMatches(UFSession uf, Spline spline, Ug11ThreadState t, int vertex)
        {
            IntPtr eval;
            uf.Eval.Initialize(spline.Tag, out eval);
            try
            {
                double[] limits = new double[2], p = new double[3], derivative = new double[3];
                uf.Eval.AskLimits(eval, limits);
                int count = t.SampleCount;
                double[] origin = t.Request.AxisOriginMm;
                double[] uAxis = t.AxisU, vAxis = t.AxisV, wAxis = t.AxisW;
                bool right = t.Request.Handedness == "right";
                for (int i = 0; i < count; i++)
                {
                    double u = (double)i / (count - 1);
                    uf.Eval.Evaluate(eval, 1, limits[0] + (limits[1] - limits[0]) * u, p, derivative);
                    if (!Near(new Point3d(p[0], p[1], p[2]), t.Point(vertex, u))) return false;
                    double[] rel = Sub(p, origin);
                    double rx = Dot(rel, uAxis);
                    double ry = Dot(rel, vAxis);
                    double dx = Dot(derivative, uAxis);
                    double dy = Dot(derivative, vAxis);
                    double dz = Dot(derivative, wAxis);
                    double cross = rx * dy - ry * dx;
                    if (dz <= 0 || (right ? cross <= 0 : cross >= 0))
                        return false;
                }
                return true;
            }
            finally { uf.Eval.Free(eval); }
        }

        private static void RequireDefinition(bool ok, string reason)
        {
            if (!ok) throw new M2ModelException("THREAD_DEFINITION_MISMATCH", reason);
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
                "Thread sweep settings changed.");
            return new Map {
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
                (target == null || blank == target.Tag), "Thread subtraction target, sign or retention changed.");
            Feature sweep = null;
            foreach (Feature parent in cut.GetParents())
                if (parent.FeatureType == "SKIN" && Read.ReadStringAttribute(parent, OpKeyAttribute) == key)
                    sweep = parent;
            RequireDefinition(sweep != null && Read.ReadStringAttribute(sweep, SweepAttribute) == "three-guide-trapezoidal" &&
                sweep.GetFeatureErrorMessages().Length == 0, "Thread is missing its parent SKIN sweep.");
            return new Map {
                { "feature_id", Read.RequiredJournalId(cut, "thread subtraction") },
                { "sweep_id", Read.RequiredJournalId(sweep, "thread sweep") },
                { "target_body_id", Read.RequiredJournalId((Body)NXObjectManager.Get(blank), "thread target") },
                { "boolean_sign", sign.ToString() }, { "retain_target", retainTarget }, { "retain_tool", retainTool },
                { "sweep", ReadSweep(uf, sweep) }, { "metadata", Read.ReadStringAttribute(cut, MetaAttribute) }
            };
        }

        private static Map ReadHelper(UFSession uf, Curve curve, string role, int i, Ug11ThreadState expected)
        {
            RequireDefinition(curve.IsBlanked, "Thread helper is visible.");
            if (role == "section")
            {
                Line line = curve as Line;
                RequireDefinition(line != null && i >= 0 && i < 4, "Invalid thread section line.");
                Point3d a = line.StartPoint, b = line.EndPoint;
                // Both endpoints fix each flank slope as well as the root and outer flats.
                RequireDefinition(expected == null || (Near(a, expected.Point(i, 0)) &&
                    Near(b, expected.Point((i + 1) % 4, 0))), "Thread section differs at vertex " + i);
                return new Map { { "start", new[] { a.X, a.Y, a.Z } }, { "end", new[] { b.X, b.Y, b.Z } } };
            }
            Spline spline = curve as Spline;
            RequireDefinition(role == "guide" && spline != null && i >= 0 && i < 3, "Invalid thread guide.");
            UFCurve.Spline data;
            uf.Curve.AskSplineData(spline.Tag, out data);
            RequireDefinition(data.order == 4 && (expected == null || GuideMatches(uf, spline, expected, i)),
                "Thread helix differs at guide " + i);
            List<double> poles = new List<double>(data.poles.Length);
            foreach (double value in data.poles) poles.Add(value);
            return new Map {
                { "order", data.order }, { "pole_count", data.num_poles }, { "rational", data.is_rational },
                { "poles", poles }, { "knots", data.knots }, { "start", data.start_param }, { "end", data.end_param }
            };
        }

        internal static Ug11ThreadBaseline CaptureThreadBaseline(Part part, UFSession uf)
        {
            return CaptureThreadBaseline(part, uf, null, null);
        }

        internal static Ug11ThreadBaseline CaptureThreadBaseline(Part part, UFSession uf, Ug11ThreadState expected, Body target)
        {
            Ug11ThreadBaseline baseline = new Ug11ThreadBaseline();
            var definitions = baseline.PersistentDefinitions;
            foreach (Feature f in part.Features.GetFeatures())
            {
                if (!f.HasUserAttribute(ThreadAttribute, NXObject.AttributeType.String, -1)) continue;
                string key = Read.ReadStringAttribute(f, OpKeyAttribute);
                RequireDefinition(f.FeatureType == "META" && f.GetFeatureErrorMessages().Length == 0 &&
                    Read.ReadStringAttribute(f, ThreadAttribute) == ThreadMode &&
                    Read.ReadStringAttribute(f, BooleanAttribute) == "three-guide-external-thread" &&
                    !String.IsNullOrEmpty(key), "Invalid native thread subtraction.");
                Map record = ReadCut(uf, f, key, expected != null && key == expected.Key ? target : null);
                record.Add("helpers", new Map());
                definitions.Add(key, record);
            }
            foreach (Curve curve in part.Curves.ToArray())
            {
                if (!curve.HasUserAttribute(OpKeyAttribute, NXObject.AttributeType.String, -1)) continue;
                string key = Read.ReadStringAttribute(curve, OpKeyAttribute);
                string role = Read.ReadStringAttribute(curve, HelperAttribute);
                int i = Int32.Parse(Read.ReadStringAttribute(curve, IndexAttribute), CultureInfo.InvariantCulture);
                RequireDefinition(definitions.ContainsKey(key), "Orphan thread helper.");
                Map helpers = (Map)definitions[key]["helpers"];
                helpers.Add(role + i, ReadHelper(uf, curve, role, i, expected != null && key == expected.Key ? expected : null));
            }
            foreach (Map record in definitions.Values)
                RequireDefinition(((Map)record["helpers"]).Count == 7, "Incomplete thread section or guides.");
            return baseline;
        }

        internal static bool PersistentDefinitionsEqual(Ug11ThreadBaseline before, Ug11ThreadBaseline after)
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
