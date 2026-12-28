using System;
using System.Collections.Generic;
using System.Linq;
using Feature = NXOpen.Features.Feature;
using BodyFeature = NXOpen.Features.BodyFeature;
using Record = System.Collections.Generic.Dictionary<string, object>;
using NXOpen;
using NXOpen.UF;
using NxSketchMcp.M2;

public sealed partial class M2OpenModelAdapter
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    : IM3SketchProjectionOperationAdapter
#endif
{
#if UG11_NATIVE_TRIAL || UG11_DIRECT

    private const double ProjectionMm = 1e-6;
    private const double ProjectionRad = 1e-7;
    private const double FullTurn = 2 * Math.PI;
    private const int ProjectionSampleCount = 65;
    private const int ProjectionPreviewStride = 4; // 17 evenly spaced points from 65 samples

    private enum ProjectionShapeKind { Line, Arc, Ellipse, Spline }

    private sealed class ProjectionShape
    {
        internal ProjectionShapeKind Kind;
        internal Point3d Start, End, Center;
        internal Vector3d X, Y, Normal;
        internal double Radius, MajorRadius, MinorRadius, Length, FoldedLength, Angle, Sweep;
        internal bool Circle, Periodic, FoldedEdgeOn;
        internal Point3d[] SamplePoints = new Point3d[0];
        internal bool IsArc { get { return Kind == ProjectionShapeKind.Arc; } }
        internal bool IsEllipse { get { return Kind == ProjectionShapeKind.Ellipse; } }
        internal bool IsSpline { get { return Kind == ProjectionShapeKind.Spline; } }
        internal string GeometryTypeName
        {
            get
            {
                if (Kind == ProjectionShapeKind.Arc) return "Arc";
                if (Kind == ProjectionShapeKind.Ellipse) return "Ellipse";
                if (Kind == ProjectionShapeKind.Spline) return "Spline";
                return "Line";
            }
        }

        internal Point3d At(double fraction)
        {
            double angle = Angle + Sweep * fraction;
            double x = Radius * Math.Cos(angle), y = Radius * Math.Sin(angle);
            return new Point3d(Center.X + X.X * x + Y.X * y, Center.Y + X.Y * x + Y.Y * y,
                Center.Z + X.Z * x + Y.Z * y);
        }
    }

    private sealed class ProjectionSource
    {
        internal NXObject Object;
        internal string Id, Tag, BodyId, SketchId;
        internal HashSet<string> Parents = new HashSet<string>();
        internal ProjectionShape Original, Expected;
    }

    private sealed class ProjectionFeature
    {
        internal Feature Native;
        internal string Signature;
        internal HashSet<string> Parents, Children;
    }

    private sealed class Ug11SketchProjectionPlan
    {
        internal M2ModelBinding Binding;
        internal State Owner;
        internal string RevisionId;
        internal M3SketchProjectionRequest Request;
        internal Sketch Sketch;
        internal string SketchId;
        internal string SketchTag;
        internal string FeatureId;
        internal string FeatureTag;
        internal Point3d SketchOrigin;
        internal Vector3d SketchXAxis;
        internal Vector3d SketchYAxis;
        internal Vector3d SketchNormal;
        internal bool DirtyBefore;
        internal string CanonicalBefore;
        internal string ExpressionsBefore;
        internal Dictionary<string, double?> VolumesBefore;
        internal Dictionary<string, string> BodySignaturesBefore;
        internal List<string> FeatureTagsBefore;
        internal HashSet<Tag> ObjectTagsBefore;
        internal Dictionary<string, Ug11CornerGeometrySnap> GeometryBefore;
        internal Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> ConstraintsBefore;
        internal Dictionary<string, string> FramesBefore;
        internal Dictionary<string, int> ReferenceStatesBefore;
        internal Dictionary<string, List<string>> PartHelperTagsBefore;
        internal string[] OutputCurveTags = new string[0];
        internal string[] OutputCurveIds = new string[0];
        internal bool Applied;
        internal M3ExecutionResult Execution;
        internal string CanonicalAfter;
        internal Dictionary<string, Ug11CornerGeometrySnap> GeometryAfter;
        internal Record NativeOperationEvidence;
        internal Record AppliedEvidence;
        internal Vector3d Direction;
        internal ProjectionSource[] Sources;
        internal string SourceSnapshotBefore, HistoryProjectionBefore, HistoryProjectionAfter;
        internal Record SourceRecordsBefore;
        internal string SolverStatusBefore;
        internal int DofBefore;
        internal HashSet<string> SketchGeometryTagsBefore;
        internal Dictionary<string, ProjectionFeature> FeatureStatesBefore;
        internal Dictionary<string, string> CurveInventoryBefore, CurveInventoryAfter;
        internal Dictionary<string, List<string>> PartHelperTagsAfter;
        internal string[] OutputCurveTypes = new string[0];
        internal string[] SectionTagsAfter;
    }

    public M3PlanSnapshot PrepareSketchProjection(M2ModelBinding binding, M3SketchProjectionRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        ValidateUg11SketchProjectionRequest(request);

        return Ug11Preparation(binding, delegate
        {
            Record captured;
            State state = Ug11PrepareState(binding, request.RevisionId, out captured);

            Sketch sketch = Ug11P2ReadSupport.FindSketch(state.Part, request.SketchId);
            string sketchId = Ug11P2ReadSupport.RequiredJournalId(sketch, "sketch");
            Part part = state.Part;
            if (!ProjectionNative(part, sketch) || sketch.Feature == null || !ProjectionNative(part, sketch.Feature))
                throw new M2ModelException("UNSUPPORTED_SKETCH_HISTORY", "Projection requires a native Work Part sketch feature");
            var plan = new Ug11SketchProjectionPlan
            {
                Binding = binding, Owner = state, RevisionId = binding.RevisionId,
                Request = CloneUg11SketchProjectionRequest(request), Sketch = sketch,
                SketchId = sketchId, SketchTag = sketch.Tag.ToString(),
                FeatureId = Ug11P2ReadSupport.RequiredJournalId(sketch.Feature, "sketch feature"),
                FeatureTag = sketch.Feature.Tag.ToString(), SketchOrigin = sketch.Origin
            };
            Matrix3x3 m = sketch.Orientation.Element;
            Vector3d x = new Vector3d(m.Xx, m.Xy, m.Xz), y = new Vector3d(m.Yx, m.Yy, m.Yz);
            Vector3d z = new Vector3d(m.Zx, m.Zy, m.Zz);
            if (!ProjectionFinite(plan.SketchOrigin) ||
                !new[] { x, y, z }.All(v => Math.Abs(Ug11PatternVectorLength(v) - 1) <= ProjectionRad) ||
                Math.Abs(Ug11Dot(x, y)) > ProjectionRad || Math.Abs(Ug11Dot(x, z)) > ProjectionRad ||
                Math.Abs(Ug11Dot(y, z)) > ProjectionRad || Ug11Dot(Ug11P2ReadSupport.Cross(x, y), z) <= 0)
                throw new M2ModelException("UNSUPPORTED_SKETCH_FRAME", "Expected a right-handed orthonormal sketch frame");
            plan.SketchXAxis = ProjectionUnit(x);
            plan.SketchYAxis = ProjectionUnit(y);
            plan.SketchNormal = ProjectionUnit(z);
            double[] d = request.DirectionXYZ;
            double scale = d.Max(v => Math.Abs(v));
            plan.Direction = ProjectionUnit(new Vector3d(d[0] / scale, d[1] / scale, d[2] / scale));
            if (!ProjectionParallel(plan.Direction, plan.SketchNormal))
                throw new M2ModelException("UNSUPPORTED_DIRECTION", "direction_xyz must follow either sketch normal");

            UFSession uf = UFSession.GetUFSession();
            plan.FeatureStatesBefore = ProjectionFeatures(part);
            plan.HistoryProjectionBefore = ProjectionHistory(plan.FeatureStatesBefore);
            plan.Sources = ProjectionSources(part, plan, false);
            plan.SourceRecordsBefore = ProjectionRecords(plan, plan.Sources, true);
            plan.SourceSnapshotBefore = M2Json.CanonicalText(ProjectionRecords(plan, plan.Sources, false));
            plan.CurveInventoryBefore = ProjectionCurves(part);
            plan.CanonicalBefore = Ug11InventoryRevision.SemanticProjection(captured, out plan.VolumesBefore);
            plan.ExpressionsBefore = M2Json.CanonicalText(captured["expressions"]);
            plan.GeometryBefore = CaptureUg11CornerGeometry(part);
            plan.ConstraintsBefore = CaptureAllUg11OffsetConstraints(part);
            plan.FramesBefore = CaptureAllUg11OffsetFrames(part);
            plan.ReferenceStatesBefore = CaptureAllUg11OffsetReferenceStates(part, uf);
            plan.PartHelperTagsBefore = CaptureUg11PatternPartHelperTags(part);
            plan.BodySignaturesBefore = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(part);
            plan.FeatureTagsBefore = CaptureUg11FeatureTags(part);
            plan.ObjectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(part, uf);
            plan.DirtyBefore = uf.Part.IsModified(part.Tag);
            plan.SketchGeometryTagsBefore = ProjectionTags(sketch.GetAllGeometry());
            var solver = sketch == null
            ? new Record(StringComparer.Ordinal) { { "status", "MISSING" }, { "degrees_of_freedom", -1 }, { "acceptable", false } }
            : CaptureUg11CornerSketchStatus(sketch);
            plan.SolverStatusBefore = (string)solver["status"];
            plan.DofBefore = (int)solver["degrees_of_freedom"];

            var frame = new Record {
                { "origin_mm", Ug11P2ReadSupport.PointList(plan.SketchOrigin) },
                { "x_axis_world", ProjectionVector(plan.SketchXAxis) },
                { "y_axis_world", ProjectionVector(plan.SketchYAxis) },
                { "normal_world", ProjectionVector(plan.SketchNormal) }
            };
            var preview = new Record {
                { "preview_type", "orthogonal_projection_to_sketch_plane" },
                { "direction_xyz_normalized", ProjectionVector(plan.Direction) },
                { "direction_alignment", "positive_or_negative_target_sketch_normal" },
                { "target_frame", frame }, { "source_snapshot", plan.SourceRecordsBefore },
                { "expected_output_geometry", plan.Sources.Select(s => (object)ProjectionExpected(plan, s)).ToList() },
                { "native_output_count", plan.Sources.Length },
                { "numeric_preview_tolerance_mm", ProjectionMm }, { "numeric_preview_angle_tolerance_rad", ProjectionRad },
                { "verification_general_tolerance_mm", ProjectionGeneralMm }
            };

            Record publicView = new Record(StringComparer.Ordinal);
            publicView.Add("kind", "edit_sketch_projection");
            publicView.Add("revision_id", binding.RevisionId);
            publicView.Add("sketch_id", request.SketchId);
            publicView.Add("sketch_tag", plan.SketchTag);
            publicView.Add("target_feature_id", plan.FeatureId);
            publicView.Add("source_curve_ids", Ug11P2ReadSupport.ObjectStrings(request.SourceCurveIds));
            publicView.Add("source_count", plan.Sources.Length);
            publicView.Add("direction_xyz", ProjectionVector(plan.Direction));
            publicView.Add("associative", request.Associative);
            publicView.Add("preview", preview);
            publicView.Add("baseline_geometry_count", plan.GeometryBefore.Count);
            publicView.Add("baseline_constraint_count", CountUg11OffsetConstraints(plan.ConstraintsBefore));
            publicView.Add("baseline_reference_curve_count", plan.ReferenceStatesBefore.Count);
            publicView.Add("baseline_feature_count", plan.FeatureStatesBefore.Count);

            return new M3PlanSnapshot
            {
                Kind = "edit_sketch_projection",
                RevisionId = binding.RevisionId,
                SketchId = request.SketchId,
                FeatureId = plan.FeatureId,
                PublicView = publicView,
                AdapterState = plan
            };
        });
    }

    private static void ValidateUg11SketchProjectionRequest(M3SketchProjectionRequest request)
    {
        if (request == null || String.IsNullOrWhiteSpace(request.RevisionId) || String.IsNullOrWhiteSpace(request.SketchId))
            throw new M2ModelException("INVALID_REQUEST", "revision_id and sketch_id are required for sketch projection");
        if (request.SourceCurveIds == null || request.SourceCurveIds.Count < 1 || request.SourceCurveIds.Count > 128)
            throw new M2ModelException("INVALID_REQUEST", "source_curve_ids must contain 1 through 128 native source identities");
        double[] d = request.DirectionXYZ;
        if (d == null || d.Length != 3 || !d.All(Ug11P2ReadSupport.IsFinite) || d.All(v => v == 0))
            throw new M2ModelException("INVALID_REQUEST", "direction_xyz must be a finite nonzero 3D vector");
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string sourceId in request.SourceCurveIds)
            if (String.IsNullOrWhiteSpace(sourceId) || !seen.Add(sourceId))
                throw new M2ModelException("INVALID_REQUEST", "source_curve_ids must contain nonempty unique native JournalIdentifiers");
    }

    private static M3SketchProjectionRequest CloneUg11SketchProjectionRequest(M3SketchProjectionRequest source)
    {
        return new M3SketchProjectionRequest
        {
            RevisionId = source.RevisionId,
            SketchId = source.SketchId,
            SourceCurveIds = new List<string>(source.SourceCurveIds),
            DirectionXYZ = (double[])source.DirectionXYZ.Clone(),
            Associative = source.Associative
        };
    }


    private static bool ProjectionNative(Part part, NXObject obj)
    {
        return !obj.IsOccurrence && obj.OwningPart != null && obj.OwningPart.Tag == part.Tag;
    }

    private static HashSet<string> ProjectionTags(IEnumerable<NXObject> objects)
    {
        return new HashSet<string>(objects.Select(o => o.Tag.ToString()));
    }

    private static ProjectionSource[] ProjectionSources(Part part, Ug11SketchProjectionPlan plan, bool byTag)
    {
        var keys = byTag ? plan.Sources.Select(s => s.Tag).ToArray() : plan.Request.SourceCurveIds.ToArray();
        var wanted = new HashSet<string>(keys);
        var found = new Dictionary<string, NXObject>();
        IEnumerable<NXObject> candidates = part.Curves.ToArray().Cast<NXObject>()
            .Concat(part.Bodies.ToArray().SelectMany(body => body.GetEdges()));
        foreach (NXObject obj in candidates)
        {
            string key = byTag ? obj.Tag.ToString() : Ug11P2ReadSupport.RequiredJournalId(obj, "projection candidate");
            if (!wanted.Contains(key)) continue;
            if (found.ContainsKey(key))
                throw new M2ModelException("AMBIGUOUS_SOURCE", "Multiple curves or edges match " + key);
            found.Add(key, obj);
        }

        UFSession uf = UFSession.GetUFSession();
        var sources = new List<ProjectionSource>();
        foreach (string key in keys)
        {
            NXObject obj;
            if (!found.TryGetValue(key, out obj))
                throw new M2ModelException("SOURCE_NOT_FOUND", "Cannot resolve projection source " + key);
            if (!ProjectionNative(part, obj))
                throw new M2ModelException("UNSUPPORTED_SOURCE", "Projection requires native Work Part sources");
            var source = new ProjectionSource { Object = obj, Tag = obj.Tag.ToString(),
                Id = Ug11P2ReadSupport.RequiredJournalId(obj, "projection source") };
            Edge edge = obj as Edge;
            if (edge != null)
            {
                Body body = edge.GetBody();
                if (body == null || !body.IsSolidBody || !ProjectionNative(part, body))
                    throw new M2ModelException("UNSUPPORTED_SOURCE", "Edge must belong to a native solid body");
                source.BodyId = Ug11P2ReadSupport.RequiredJournalId(body, "source body");
                Tag[] parents;
                uf.Modl.AskEdgeFeats(edge.Tag, out parents);
                if (parents != null)
                    foreach (Tag tag in parents)
                        if (plan.FeatureStatesBefore.ContainsKey(tag.ToString())) source.Parents.Add(tag.ToString());
            }
            else
            {
                Tag owner, feature;
                uf.Sket.AskSketchOfGeom(obj.Tag, out owner);
                if (owner == plan.Sketch.Tag)
                    throw new M2ModelException("SKETCH_SOURCE_TARGET_MISMATCH", "Source belongs to the target sketch");
                if (owner != Tag.Null)
                {
                    Sketch sk = part.Sketches.ToArray().FirstOrDefault(s => s.Tag == owner);
                    if (sk == null || sk.Feature == null)
                        throw new M2ModelException("UNSUPPORTED_SOURCE", "Cannot resolve source sketch feature");
                    source.SketchId = Ug11P2ReadSupport.RequiredJournalId(sk, "source sketch");
                    source.Parents.Add(sk.Feature.Tag.ToString());
                }
                uf.Modl.AskObjectFeat(obj.Tag, out feature);
                if (feature != Tag.Null) source.Parents.Add(feature.ToString());
            }
            if (source.Parents.Any(t => !plan.FeatureStatesBefore.ContainsKey(t)))
                throw new M2ModelException("MODEL_READ_FAILED", "Source feature is absent from the Work Part history");
            source.Original = ProjectionReadShape(obj);
            source.Expected = ProjectionToPlane(plan, source);
            sources.Add(source);
        }
        return sources.ToArray();
    }

    private static double ProjectionPositiveMod(double angle, double period)
    {
        double m = angle % period;
        return m < 0 ? m + period : m;
    }

    private static Point3d ProjectionEvalPoint(UFSession uf, IntPtr eval, double param)
    {
        double[] pt = new double[3];
        uf.Eval.Evaluate(eval, 0, param, pt, new double[0]);
        Point3d p = new Point3d(pt[0], pt[1], pt[2]);
        if (!ProjectionFinite(p))
            throw new M2ModelException("UNSUPPORTED_SOURCE", "Curve or edge evaluator returned non-finite coordinates");
        return p;
    }

    private static Vector3d ProjectionEvalFirstDerivative(UFSession uf, IntPtr eval, double param, out Point3d point)
    {
        double[] pt = new double[3];
        double[] deriv = new double[3];
        uf.Eval.Evaluate(eval, 1, param, pt, deriv);
        point = new Point3d(pt[0], pt[1], pt[2]);
        Vector3d v = new Vector3d(deriv[0], deriv[1], deriv[2]);
        if (!ProjectionFinite(point) || !Ug11P2ReadSupport.IsFinite(v.X) ||
            !Ug11P2ReadSupport.IsFinite(v.Y) || !Ug11P2ReadSupport.IsFinite(v.Z))
            throw new M2ModelException("UNSUPPORTED_SOURCE", "Curve or edge evaluator returned non-finite derivative");
        return v;
    }

    private static Point3d[] ProjectionSampleLinear(Point3d start, Point3d end, int count)
    {
        var pts = new Point3d[count];
        for (int i = 0; i < count; i++)
        {
            double t = (double)i / (count - 1);
            pts[i] = new Point3d(start.X + (end.X - start.X) * t, start.Y + (end.Y - start.Y) * t,
                start.Z + (end.Z - start.Z) * t);
        }
        return pts;
    }

    private static Point3d[] ProjectionSampleArc(ProjectionShape shape, int count)
    {
        var pts = new Point3d[count];
        for (int i = 0; i < count; i++) pts[i] = shape.At((double)i / (count - 1));
        return pts;
    }

    private static Point3d[] ProjectionSampleEvaluator(UFSession uf, IntPtr eval, double u0, double u1, int count)
    {
        var pts = new Point3d[count];
        for (int i = 0; i < count; i++)
        {
            double u = i == 0 ? u0 : (i == count - 1 ? u1 : u0 + (u1 - u0) * ((double)i / (count - 1)));
            pts[i] = ProjectionEvalPoint(uf, eval, u);
        }
        return pts;
    }

    private static double ProjectionPolylineLength(Point3d[] pts)
    {
        double total = 0;
        for (int i = 1; i < pts.Length; i++) total += ProjectionDistance(pts[i - 1], pts[i]);
        return total;
    }

    private static double ProjectionProjectedSpeed(Vector3d velocity, Vector3d planeNormal)
    {
        double k = Ug11Dot(velocity, planeNormal);
        return Ug11PatternVectorLength(new Vector3d(velocity.X - k * planeNormal.X,
            velocity.Y - k * planeNormal.Y, velocity.Z - k * planeNormal.Z));
    }

    private static double ProjectionAdaptiveSimpsonRecurse(Func<double, double> f, double a, double b,
        double fa, double fm, double fb, double whole, double tol, int depth)
    {
        double m = 0.5 * (a + b);
        double lm = 0.5 * (a + m), rm = 0.5 * (m + b);
        double flm = f(lm), frm = f(rm);
        double left = (m - a) * (fa + 4.0 * flm + fm) / 6.0;
        double right = (b - m) * (fm + 4.0 * frm + fb) / 6.0;
        double delta = left + right - whole;
        if (depth <= 0 || Math.Abs(delta) <= 15.0 * tol)
            return left + right + delta / 15.0;
        return ProjectionAdaptiveSimpsonRecurse(f, a, m, fa, flm, fm, left, 0.5 * tol, depth - 1) +
            ProjectionAdaptiveSimpsonRecurse(f, m, b, fm, frm, fb, right, 0.5 * tol, depth - 1);
    }

    private static double ProjectionAdaptiveIntegrate(Func<double, double> f, double a, double b, double tol)
    {
        // Partition into 16 base panels first so symmetric/periodic integrands cannot alias on a coarse check.
        const int basePanels = 16;
        double total = 0;
        double subTol = tol / basePanels;
        for (int i = 0; i < basePanels; i++)
        {
            double x0 = i == 0 ? a : a + (b - a) * ((double)i / basePanels);
            double x1 = i == basePanels - 1 ? b : a + (b - a) * ((double)(i + 1) / basePanels);
            double xm = 0.5 * (x0 + x1);
            double fx0 = f(x0), fxm = f(xm), fx1 = f(x1);
            double whole = (x1 - x0) * (fx0 + 4.0 * fxm + fx1) / 6.0;
            total += ProjectionAdaptiveSimpsonRecurse(f, x0, x1, fx0, fxm, fx1, whole, subTol, 14);
        }
        return total;
    }

    private static double ProjectionArcProjectedLength(ProjectionShape arc, Vector3d planeNormal)
    {
        double absSweep = Math.Abs(arc.Sweep);
        return ProjectionAdaptiveIntegrate(delegate(double t)
        {
            double angle = arc.Angle + arc.Sweep * t;
            double s = Math.Sin(angle), c = Math.Cos(angle);
            Vector3d tangent = new Vector3d(
                arc.Radius * absSweep * (-s * arc.X.X + c * arc.Y.X),
                arc.Radius * absSweep * (-s * arc.X.Y + c * arc.Y.Y),
                arc.Radius * absSweep * (-s * arc.X.Z + c * arc.Y.Z));
            return ProjectionProjectedSpeed(tangent, planeNormal);
        }, 0.0, 1.0, 1e-9);
    }

    private static bool ProjectionSamplesPlanarParallel(Point3d[] samples, Vector3d planeNormal)
    {
        if (samples == null || samples.Length < 2) return false;
        Point3d p0 = samples[0];
        for (int i = 1; i < samples.Length; i++)
        {
            double d = Math.Abs(Ug11Dot(new Vector3d(samples[i].X - p0.X, samples[i].Y - p0.Y, samples[i].Z - p0.Z), planeNormal));
            if (d > ProjectionMm) return false;
        }
        return true;
    }

    private static double ProjectionEvaluatorProjectedLength(Tag objTag, Vector3d planeNormal)
    {
        UFSession uf = UFSession.GetUFSession();
        IntPtr eval = IntPtr.Zero;
        try
        {
            uf.Eval.Initialize2(objTag, out eval);
            if (eval == IntPtr.Zero)
                throw new M2ModelException("UNSUPPORTED_SOURCE", "UF evaluator unavailable during projected length integration");
            double[] limits = new double[2];
            uf.Eval.AskLimits(eval, limits);
            if (!Ug11P2ReadSupport.IsFinite(limits[0]) || !Ug11P2ReadSupport.IsFinite(limits[1]) || limits[1] <= limits[0])
                throw new M2ModelException("UNSUPPORTED_SOURCE", "Invalid parameter limits during projected length integration");
            double u0 = limits[0], u1 = limits[1];
            double length = ProjectionAdaptiveIntegrate(delegate(double u)
            {
                double clamped = u <= u0 ? u0 : (u >= u1 ? u1 : u);
                Point3d ignored;
                Vector3d dP = ProjectionEvalFirstDerivative(uf, eval, clamped, out ignored);
                return ProjectionProjectedSpeed(dP, planeNormal);
            }, u0, u1, 1e-9);
            if (!Ug11P2ReadSupport.IsFinite(length))
                throw new M2ModelException("UNSUPPORTED_SOURCE", "Projected arc length integration produced non-finite value");
            return length;
        }
        catch (M2ModelException) { throw; }
        catch (Exception ex)
        {
            throw new M2ModelException("UNSUPPORTED_SOURCE",
                "Projected length evaluation failed (" + ex.GetType().Name + ")");
        }
        finally
        {
            if (eval != IntPtr.Zero) uf.Eval.Free(eval);
        }
    }

    private static bool ProjectionSweepContainsAngle(double startAngle, double directedSweep, double targetAngle)
    {
        double absSweep = Math.Abs(directedSweep);
        if (absSweep >= FullTurn - ProjectionRad) return true;
        double delta = directedSweep >= 0
            ? ProjectionPositiveMod(targetAngle - startAngle, FullTurn)
            : ProjectionPositiveMod(startAngle - targetAngle, FullTurn);
        return delta > ProjectionRad && delta < absSweep - ProjectionRad;
    }

    private static double ProjectionRefineExtremum(UFSession uf, IntPtr eval, double a, double b,
        Point3d origin, Vector3d axis, bool findMax)
    {
        const double invPhi = 0.6180339887498949;
        double c = b - invPhi * (b - a);
        double d = a + invPhi * (b - a);
        Point3d pc = ProjectionEvalPoint(uf, eval, c);
        Point3d pd = ProjectionEvalPoint(uf, eval, d);
        double fc = Ug11Dot(new Vector3d(pc.X - origin.X, pc.Y - origin.Y, pc.Z - origin.Z), axis);
        double fd = Ug11Dot(new Vector3d(pd.X - origin.X, pd.Y - origin.Y, pd.Z - origin.Z), axis);
        for (int iter = 0; iter < 32; iter++)
        {
            if (findMax ? fc < fd : fc > fd)
            {
                a = c; c = d; fc = fd;
                d = a + invPhi * (b - a);
                pd = ProjectionEvalPoint(uf, eval, d);
                fd = Ug11Dot(new Vector3d(pd.X - origin.X, pd.Y - origin.Y, pd.Z - origin.Z), axis);
            }
            else
            {
                b = d; d = c; fd = fc;
                c = b - invPhi * (b - a);
                pc = ProjectionEvalPoint(uf, eval, c);
                fc = Ug11Dot(new Vector3d(pc.X - origin.X, pc.Y - origin.Y, pc.Z - origin.Z), axis);
            }
        }
        return findMax ? Math.Max(fc, fd) : Math.Min(fc, fd);
    }

    private static ProjectionShape ProjectionReadShape(NXObject obj)
    {
        var shape = new ProjectionShape();
        Line line = obj as Line;
        Arc arc = obj as Arc;
        Edge edge = obj as Edge;
        Ellipse ellipse = obj as Ellipse;
        UFSession uf = UFSession.GetUFSession();

        shape.Length = edge == null ? ((Curve)obj).GetLength() : edge.GetLength();
        if (!Ug11P2ReadSupport.IsFinite(shape.Length) || shape.Length <= ProjectionMm)
            throw new M2ModelException("DEGENERATE_SOURCE", "Source length must exceed 1e-6 mm");

        if (line != null)
        {
            shape.Kind = ProjectionShapeKind.Line;
            shape.Start = line.StartPoint;
            shape.End = line.EndPoint;
            if (!ProjectionFinite(shape.Start) || !ProjectionFinite(shape.End))
                throw new M2ModelException("UNSUPPORTED_SOURCE", "Non-finite line endpoints");
            shape.SamplePoints = ProjectionSampleLinear(shape.Start, shape.End, ProjectionSampleCount);
            return shape;
        }
        if (edge != null && edge.SolidEdgeType == Edge.EdgeType.Linear)
        {
            shape.Kind = ProjectionShapeKind.Line;
            edge.GetVertices(out shape.Start, out shape.End);
            if (!ProjectionFinite(shape.Start) || !ProjectionFinite(shape.End))
                throw new M2ModelException("UNSUPPORTED_SOURCE", "Non-finite linear edge endpoints");
            shape.SamplePoints = ProjectionSampleLinear(shape.Start, shape.End, ProjectionSampleCount);
            return shape;
        }
        if (arc != null)
        {
            shape.Kind = ProjectionShapeKind.Arc;
            arc.GetOrientation(out shape.Center, out shape.X, out shape.Y);
            shape.Center = arc.CenterPoint;
            shape.Radius = arc.Radius;
            shape.Angle = arc.StartAngle;
            try { shape.Sweep = Ug11PatternArcSweep(arc); }
            catch (M2ModelException ex)
            {
                if (String.Equals(ex.Code, "INVALID_ARC_SWEEP", StringComparison.Ordinal))
                    throw new M2ModelException("UNSUPPORTED_SOURCE", ex.Message);
                throw;
            }
            FinalizeCircularShape(shape);
            return shape;
        }
        if (edge != null && edge.SolidEdgeType == Edge.EdgeType.Circular)
        {
            shape.Kind = ProjectionShapeKind.Arc;
            IntPtr eval = IntPtr.Zero;
            try
            {
                uf.Eval.Initialize2(edge.Tag, out eval);
                if (eval == IntPtr.Zero)
                    throw new M2ModelException("UNSUPPORTED_SOURCE", "UF evaluator unavailable for circular edge");
                UFEval.Arc circle;
                uf.Eval.AskArc(eval, out circle);
                double[] limits = new double[2];
                uf.Eval.AskLimits(eval, limits);
                shape.Center = new Point3d(circle.center[0], circle.center[1], circle.center[2]);
                shape.Radius = circle.radius;
                shape.X = ProjectionUnit(ProjectionAxis(circle.x_axis));
                shape.Y = ProjectionUnit(ProjectionAxis(circle.y_axis));
                if (!ProjectionFinite(shape.Center) || !Ug11P2ReadSupport.IsFinite(shape.Radius) || shape.Radius <= ProjectionMm)
                    throw new M2ModelException("UNSUPPORTED_SOURCE", "Invalid circular edge center or radius");
                if (Math.Abs(Ug11Dot(shape.X, shape.Y)) > ProjectionRad)
                    throw new M2ModelException("UNSUPPORTED_SOURCE", "Circular edge axes are not perpendicular");
                shape.Normal = ProjectionUnit(Ug11P2ReadSupport.Cross(shape.X, shape.Y));

                if (circle.is_periodic)
                {
                    shape.Angle = 0;
                    shape.Sweep = FullTurn;
                    FinalizeCircularShape(shape);
                    return shape;
                }

                // Trimmed circular solid edge: reconstruct exact directed sweep from evaluated endpoints & midpoint.
                if (!Ug11P2ReadSupport.IsFinite(limits[0]) || !Ug11P2ReadSupport.IsFinite(limits[1]) || limits[1] <= limits[0])
                    throw new M2ModelException("UNSUPPORTED_SOURCE", "Invalid trimmed circular edge parameter limits");
                Point3d p0 = ProjectionEvalPoint(uf, eval, limits[0]);
                Point3d pMid = ProjectionEvalPoint(uf, eval, 0.5 * (limits[0] + limits[1]));
                Point3d p1 = ProjectionEvalPoint(uf, eval, limits[1]);
                Point3d v0, v1;
                edge.GetVertices(out v0, out v1);
                bool vertsMatch =
                    (ProjectionDistance(p0, v0) <= 1e-4 && ProjectionDistance(p1, v1) <= 1e-4) ||
                    (ProjectionDistance(p0, v1) <= 1e-4 && ProjectionDistance(p1, v0) <= 1e-4);
                if (!vertsMatch)
                    throw new M2ModelException("UNSUPPORTED_SOURCE", "Trimmed circular edge vertices disagree with evaluated endpoints");

                Vector3d d0 = new Vector3d(p0.X - shape.Center.X, p0.Y - shape.Center.Y, p0.Z - shape.Center.Z);
                Vector3d d1 = new Vector3d(p1.X - shape.Center.X, p1.Y - shape.Center.Y, p1.Z - shape.Center.Z);
                double a0 = Math.Atan2(Ug11Dot(d0, shape.Y), Ug11Dot(d0, shape.X));
                double a1 = Math.Atan2(Ug11Dot(d1, shape.Y), Ug11Dot(d1, shape.X));
                double ccw = ProjectionPositiveMod(a1 - a0, FullTurn);
                double cw = -(FullTurn - ccw);
                double measured = shape.Length / shape.Radius;
                double[] candidates = ccw <= ProjectionRad
                    ? new[] { ccw, -ccw, FullTurn, -FullTurn }
                    : new[] { ccw, cw };
                double midTol = Math.Min(1e-4, 0.25 * shape.Radius);
                double chosenSweep = Double.NaN;
                double bestScore = Double.PositiveInfinity;
                foreach (double cand in candidates)
                {
                    if (Math.Abs(cand) <= ProjectionRad) continue;
                    double lenErr = Math.Abs(Math.Abs(cand) - measured);
                    if (lenErr > 1e-4) continue;
                    double midAng = a0 + 0.5 * cand;
                    Point3d expectedMid = new Point3d(
                        shape.Center.X + shape.Radius * (Math.Cos(midAng) * shape.X.X + Math.Sin(midAng) * shape.Y.X),
                        shape.Center.Y + shape.Radius * (Math.Cos(midAng) * shape.X.Y + Math.Sin(midAng) * shape.Y.Y),
                        shape.Center.Z + shape.Radius * (Math.Cos(midAng) * shape.X.Z + Math.Sin(midAng) * shape.Y.Z));
                    double midErr = ProjectionDistance(pMid, expectedMid);
                    if (midErr <= midTol && midErr < bestScore)
                    {
                        bestScore = midErr;
                        chosenSweep = cand;
                    }
                }
                if (!Ug11P2ReadSupport.IsFinite(chosenSweep))
                    throw new M2ModelException("UNSUPPORTED_SOURCE", "Could not determine trimmed circular edge sweep consistently");
                shape.Angle = a0;
                shape.Sweep = chosenSweep;
                FinalizeCircularShape(shape);
                return shape;
            }
            catch (M2ModelException) { throw; }
            catch (Exception ex)
            {
                throw new M2ModelException("UNSUPPORTED_SOURCE",
                    "Circular edge could not be evaluated (" + ex.GetType().Name + ")");
            }
            finally
            {
                if (eval != IntPtr.Zero) uf.Eval.Free(eval);
            }
        }

        if (ellipse != null || (edge != null && edge.SolidEdgeType == Edge.EdgeType.Elliptical))
        {
            IntPtr eval = IntPtr.Zero;
            try
            {
                uf.Eval.Initialize2(obj.Tag, out eval);
                if (eval == IntPtr.Zero)
                    throw new M2ModelException("UNSUPPORTED_SOURCE", "UF evaluator unavailable for elliptical source");
                UFEval.Ellipse ufEll;
                uf.Eval.AskEllipse(eval, out ufEll);
                double[] limits = new double[2];
                uf.Eval.AskLimits(eval, limits);
                if (!Ug11P2ReadSupport.IsFinite(limits[0]) || !Ug11P2ReadSupport.IsFinite(limits[1]) || limits[1] <= limits[0])
                    throw new M2ModelException("UNSUPPORTED_SOURCE", "Invalid elliptical parameter limits");
                shape.Kind = ProjectionShapeKind.Ellipse;
                shape.Center = new Point3d(ufEll.center[0], ufEll.center[1], ufEll.center[2]);
                shape.MajorRadius = ufEll.major;
                shape.MinorRadius = ufEll.minor;
                shape.X = ProjectionUnit(ProjectionAxis(ufEll.x_axis));
                shape.Y = ProjectionUnit(ProjectionAxis(ufEll.y_axis));
                if (shape.MinorRadius > shape.MajorRadius)
                {
                    // Normalize major >= minor while preserving right-handed plane normal (Cross(Y, -X) == Cross(X, Y)).
                    double tmp = shape.MajorRadius;
                    shape.MajorRadius = shape.MinorRadius;
                    shape.MinorRadius = tmp;
                    Vector3d oldX = shape.X;
                    shape.X = shape.Y;
                    shape.Y = new Vector3d(-oldX.X, -oldX.Y, -oldX.Z);
                }
                if (!ProjectionFinite(shape.Center) || !Ug11P2ReadSupport.IsFinite(shape.MajorRadius) ||
                    !Ug11P2ReadSupport.IsFinite(shape.MinorRadius) || shape.MajorRadius <= ProjectionMm ||
                    shape.MinorRadius <= ProjectionMm || Math.Abs(Ug11Dot(shape.X, shape.Y)) > ProjectionRad)
                    throw new M2ModelException("UNSUPPORTED_SOURCE", "Invalid elliptical source definition");
                shape.Normal = ProjectionUnit(Ug11P2ReadSupport.Cross(shape.X, shape.Y));
                shape.Periodic = ufEll.is_periodic;
                shape.SamplePoints = ProjectionSampleEvaluator(uf, eval, limits[0], limits[1], ProjectionSampleCount);
                shape.Start = shape.SamplePoints[0];
                shape.End = shape.SamplePoints[shape.SamplePoints.Length - 1];
                return shape;
            }
            catch (M2ModelException) { throw; }
            catch (Exception ex)
            {
                throw new M2ModelException("UNSUPPORTED_SOURCE",
                    "Elliptical source could not be evaluated (" + ex.GetType().Name + ")");
            }
            finally
            {
                if (eval != IntPtr.Zero) uf.Eval.Free(eval);
            }
        }

        // General evaluable curve (Spline, etc.) or solid edge (Spline, Intersection, etc.).
        if (obj is Curve || edge != null)
        {
            IntPtr eval = IntPtr.Zero;
            try
            {
                uf.Eval.Initialize2(obj.Tag, out eval);
                if (eval == IntPtr.Zero)
                    throw new M2ModelException("UNSUPPORTED_SOURCE", "UF evaluator unavailable for source " + obj.GetType().Name);
                double[] limits = new double[2];
                uf.Eval.AskLimits(eval, limits);
                if (!Ug11P2ReadSupport.IsFinite(limits[0]) || !Ug11P2ReadSupport.IsFinite(limits[1]) || limits[1] <= limits[0])
                    throw new M2ModelException("UNSUPPORTED_SOURCE", "Invalid parameter limits for source " + obj.GetType().Name);
                bool isPeriodic;
                uf.Eval.IsPeriodic(eval, out isPeriodic);
                shape.Kind = ProjectionShapeKind.Spline;
                shape.Periodic = isPeriodic;
                shape.SamplePoints = ProjectionSampleEvaluator(uf, eval, limits[0], limits[1], ProjectionSampleCount);
                shape.Start = shape.SamplePoints[0];
                shape.End = shape.SamplePoints[shape.SamplePoints.Length - 1];
                return shape;
            }
            catch (M2ModelException) { throw; }
            catch (Exception ex)
            {
                throw new M2ModelException("UNSUPPORTED_SOURCE",
                    "Source geometry could not be evaluated (" + ex.GetType().Name + ")");
            }
            finally
            {
                if (eval != IntPtr.Zero) uf.Eval.Free(eval);
            }
        }

        throw new M2ModelException("UNSUPPORTED_SOURCE", "Expected a native Curve or solid Edge");
    }

    private static void FinalizeCircularShape(ProjectionShape shape)
    {
        if (!ProjectionFinite(shape.Center) || !Ug11P2ReadSupport.IsFinite(shape.Radius) ||
            shape.Radius <= ProjectionMm || !Ug11P2ReadSupport.IsFinite(shape.Angle))
            throw new M2ModelException("UNSUPPORTED_SOURCE", "Invalid circular center, radius or start angle");
        shape.X = ProjectionUnit(shape.X);
        shape.Y = ProjectionUnit(shape.Y);
        if (Math.Abs(Ug11Dot(shape.X, shape.Y)) > ProjectionRad)
            throw new M2ModelException("UNSUPPORTED_SOURCE", "Circular axes are not perpendicular");
        shape.Normal = ProjectionUnit(Ug11P2ReadSupport.Cross(shape.X, shape.Y));
        double measured = shape.Length / shape.Radius;
        if (Math.Abs(shape.Sweep) <= ProjectionRad && Math.Abs(measured - FullTurn) <= 1e-4)
            shape.Sweep = FullTurn;
        double sweep = Math.Abs(shape.Sweep);
        if (!Ug11P2ReadSupport.IsFinite(sweep) || sweep <= ProjectionRad || sweep > FullTurn + 1e-4 ||
            Math.Abs(measured - sweep) > 1e-4)
            throw new M2ModelException("UNSUPPORTED_SOURCE", "Invalid circular sweep or inconsistent arc length");
        shape.Start = shape.At(0);
        shape.End = shape.At(1);
        shape.Circle = Math.Abs(sweep - FullTurn) <= ProjectionRad && ProjectionDistance(shape.Start, shape.End) <= ProjectionMm;
        shape.Periodic = shape.Circle;
        shape.SamplePoints = ProjectionSampleArc(shape, ProjectionSampleCount);
    }

    private static ProjectionShape ProjectionToPlane(Ug11SketchProjectionPlan plan, ProjectionSource sourceObj)
    {
        ProjectionShape source = sourceObj.Original;
        if (source.Kind == ProjectionShapeKind.Line)
        {
            var lineRes = new ProjectionShape
            {
                Kind = ProjectionShapeKind.Line,
                Start = ProjectionPoint(plan, source.Start),
                End = ProjectionPoint(plan, source.End)
            };
            lineRes.Length = ProjectionDistance(lineRes.Start, lineRes.End);
            if (!Ug11P2ReadSupport.IsFinite(lineRes.Length) || lineRes.Length <= ProjectionMm)
                throw new M2ModelException("DEGENERATE_PROJECTION", "Projected line length must exceed 1e-6 mm");
            lineRes.SamplePoints = ProjectionSampleLinear(lineRes.Start, lineRes.End, ProjectionSampleCount);
            return lineRes;
        }

        if (source.Kind == ProjectionShapeKind.Arc)
        {
            double normalDot = Ug11Dot(source.Normal, plan.SketchNormal);
            if (ProjectionParallel(source.Normal, plan.SketchNormal))
            {
                var arcRes = new ProjectionShape
                {
                    Kind = ProjectionShapeKind.Arc,
                    Start = ProjectionPoint(plan, source.Start),
                    End = ProjectionPoint(plan, source.End),
                    Center = ProjectionPoint(plan, source.Center),
                    X = ProjectionPlanarAxis(source.X, plan.SketchNormal),
                    Y = ProjectionPlanarAxis(source.Y, plan.SketchNormal),
                    Radius = source.Radius,
                    Length = source.Length,
                    Angle = source.Angle,
                    Sweep = source.Sweep,
                    Circle = source.Circle,
                    Periodic = source.Periodic
                };
                arcRes.Normal = ProjectionUnit(Ug11P2ReadSupport.Cross(arcRes.X, arcRes.Y));
                arcRes.SamplePoints = ProjectionSampleArc(arcRes, ProjectionSampleCount);
                return arcRes;
            }

            Vector3d uMaj = ProjectionUnit(Ug11P2ReadSupport.Cross(source.Normal, plan.SketchNormal));
            Point3d cProj = ProjectionPoint(plan, source.Center);
            double minorRadius = source.Radius * Math.Abs(normalDot);

            // Perpendicular / edge-on circular arc or full circle projects to a straight Line segment.
            if (minorRadius <= ProjectionMm)
            {
                double sMin, sMax;
                bool folded = false;
                if (source.Circle)
                {
                    sMin = -source.Radius;
                    sMax = source.Radius;
                    folded = true;
                }
                else
                {
                    Vector3d d0 = new Vector3d(source.Start.X - source.Center.X, source.Start.Y - source.Center.Y, source.Start.Z - source.Center.Z);
                    Vector3d d1 = new Vector3d(source.End.X - source.Center.X, source.End.Y - source.Center.Y, source.End.Z - source.Center.Z);
                    double s0 = Ug11Dot(d0, uMaj);
                    double s1 = Ug11Dot(d1, uMaj);
                    sMin = Math.Min(s0, s1);
                    sMax = Math.Max(s0, s1);
                    double phiMax = Math.Atan2(Ug11Dot(source.Y, uMaj), Ug11Dot(source.X, uMaj));
                    double phiMin = phiMax + Math.PI;
                    if (ProjectionSweepContainsAngle(source.Angle, source.Sweep, phiMax))
                        sMax = source.Radius;
                    if (ProjectionSweepContainsAngle(source.Angle, source.Sweep, phiMin))
                        sMin = -source.Radius;
                    folded = (sMin < Math.Min(s0, s1) - ProjectionMm) || (sMax > Math.Max(s0, s1) + ProjectionMm);
                }
                double span = sMax - sMin;
                if (!Ug11P2ReadSupport.IsFinite(span) || span <= ProjectionMm)
                    throw new M2ModelException("DEGENERATE_PROJECTION", "Projected edge-on arc length must exceed 1e-6 mm");
                Point3d pStart = new Point3d(cProj.X + sMin * uMaj.X, cProj.Y + sMin * uMaj.Y, cProj.Z + sMin * uMaj.Z);
                Point3d pEnd = new Point3d(cProj.X + sMax * uMaj.X, cProj.Y + sMax * uMaj.Y, cProj.Z + sMax * uMaj.Z);
                double foldedLen = folded ? ProjectionArcProjectedLength(source, plan.SketchNormal) : span;
                return new ProjectionShape
                {
                    Kind = ProjectionShapeKind.Line,
                    Start = pStart,
                    End = pEnd,
                    Length = span,
                    FoldedLength = foldedLen,
                    FoldedEdgeOn = folded,
                    SamplePoints = ProjectionSampleLinear(pStart, pEnd, ProjectionSampleCount)
                };
            }

            // General tilted circular arc or full circle projects analytically to an Ellipse / EllipticalArc.
            Vector3d uMin = ProjectionUnit(Ug11P2ReadSupport.Cross(plan.SketchNormal, uMaj));
            Point3d[] projSamples = source.SamplePoints.Select(p => ProjectionPoint(plan, p)).ToArray();
            double projArcLen = ProjectionArcProjectedLength(source, plan.SketchNormal);
            if (!Ug11P2ReadSupport.IsFinite(projArcLen) || projArcLen <= ProjectionMm)
                throw new M2ModelException("DEGENERATE_PROJECTION", "Projected tilted arc length must exceed 1e-6 mm");
            return new ProjectionShape
            {
                Kind = ProjectionShapeKind.Ellipse,
                Center = cProj,
                MajorRadius = source.Radius,
                MinorRadius = minorRadius,
                X = uMaj,
                Y = uMin,
                Normal = plan.SketchNormal,
                Periodic = source.Circle,
                Start = projSamples[0],
                End = projSamples[projSamples.Length - 1],
                Length = projArcLen,
                SamplePoints = projSamples
            };
        }

        if (source.Kind == ProjectionShapeKind.Ellipse)
        {
            Point3d cProj = ProjectionPoint(plan, source.Center);
            Point3d[] projSamples = source.SamplePoints.Select(p => ProjectionPoint(plan, p)).ToArray();

            // 2D SVD of projected semi-axis vectors [Proj(major*X), Proj(minor*Y)] in target sketch basis.
            double ax = source.MajorRadius * Ug11Dot(source.X, plan.SketchXAxis);
            double ay = source.MajorRadius * Ug11Dot(source.X, plan.SketchYAxis);
            double bx = source.MinorRadius * Ug11Dot(source.Y, plan.SketchXAxis);
            double by = source.MinorRadius * Ug11Dot(source.Y, plan.SketchYAxis);
            double g11 = ax * ax + bx * bx;
            double g22 = ay * ay + by * by;
            double g12 = ax * ay + bx * by;
            double halfTrace = 0.5 * (g11 + g22);
            double disc = Math.Sqrt(Math.Max(0.0, 0.25 * (g11 - g22) * (g11 - g22) + g12 * g12));
            double sigma1 = Math.Sqrt(Math.Max(0.0, halfTrace + disc));
            // Determinant identity sigma1*sigma2 = |det(M)| avoids catastrophic cancellation when edge-on.
            double sigma2 = sigma1 > 0 ? Math.Abs(ax * by - ay * bx) / sigma1 : 0.0;
            if (!Ug11P2ReadSupport.IsFinite(sigma1) || sigma1 <= ProjectionMm)
                throw new M2ModelException("DEGENERATE_PROJECTION", "Projected ellipse major semi-axis must exceed 1e-6 mm");

            double alpha = 0.5 * Math.Atan2(2.0 * g12, g11 - g22);
            double ca = Math.Cos(alpha), sa = Math.Sin(alpha);
            Vector3d uMaj = ProjectionUnit(new Vector3d(
                ca * plan.SketchXAxis.X + sa * plan.SketchYAxis.X,
                ca * plan.SketchXAxis.Y + sa * plan.SketchYAxis.Y,
                ca * plan.SketchXAxis.Z + sa * plan.SketchYAxis.Z));
            Vector3d uMin = ProjectionUnit(Ug11P2ReadSupport.Cross(plan.SketchNormal, uMaj));

            if (sigma2 <= ProjectionMm)
            {
                // Edge-on ellipse projects to a straight Line segment along uMaj.
                double sMin, sMax;
                bool folded = source.Periodic;
                if (source.Periodic)
                {
                    sMin = -sigma1;
                    sMax = sigma1;
                }
                else
                {
                    int n = projSamples.Length;
                    double sStart = Ug11Dot(new Vector3d(projSamples[0].X - cProj.X, projSamples[0].Y - cProj.Y, projSamples[0].Z - cProj.Z), uMaj);
                    double sEnd = Ug11Dot(new Vector3d(projSamples[n - 1].X - cProj.X, projSamples[n - 1].Y - cProj.Y, projSamples[n - 1].Z - cProj.Z), uMaj);
                    int iMin = 0, iMax = 0;
                    sMin = Double.PositiveInfinity;
                    sMax = Double.NegativeInfinity;
                    for (int i = 0; i < n; i++)
                    {
                        double s = Ug11Dot(new Vector3d(projSamples[i].X - cProj.X, projSamples[i].Y - cProj.Y, projSamples[i].Z - cProj.Z), uMaj);
                        if (s < sMin) { sMin = s; iMin = i; }
                        if (s > sMax) { sMax = s; iMax = i; }
                    }
                    UFSession uf = UFSession.GetUFSession();
                    IntPtr eval = IntPtr.Zero;
                    try
                    {
                        uf.Eval.Initialize2(sourceObj.Object.Tag, out eval);
                        if (eval == IntPtr.Zero)
                            throw new M2ModelException("UNSUPPORTED_SOURCE", "UF evaluator unavailable for edge-on ellipse refinement");
                        double[] limits = new double[2];
                        uf.Eval.AskLimits(eval, limits);
                        double step = (limits[1] - limits[0]) / (n - 1);
                        double minA = iMin == 0 ? limits[0] : limits[0] + (iMin - 1) * step;
                        double minB = iMin == n - 1 ? limits[1] : limits[0] + (iMin + 1) * step;
                        double maxA = iMax == 0 ? limits[0] : limits[0] + (iMax - 1) * step;
                        double maxB = iMax == n - 1 ? limits[1] : limits[0] + (iMax + 1) * step;
                        sMin = Math.Min(sMin, ProjectionRefineExtremum(uf, eval, minA, minB, source.Center, uMaj, false));
                        sMax = Math.Max(sMax, ProjectionRefineExtremum(uf, eval, maxA, maxB, source.Center, uMaj, true));
                        // Also check boundary intervals in case a true apex sits strictly inside [0, 1] or [n-2, n-1].
                        sMin = Math.Min(sMin, ProjectionRefineExtremum(uf, eval, limits[0], limits[0] + step, source.Center, uMaj, false));
                        sMin = Math.Min(sMin, ProjectionRefineExtremum(uf, eval, limits[1] - step, limits[1], source.Center, uMaj, false));
                        sMax = Math.Max(sMax, ProjectionRefineExtremum(uf, eval, limits[0], limits[0] + step, source.Center, uMaj, true));
                        sMax = Math.Max(sMax, ProjectionRefineExtremum(uf, eval, limits[1] - step, limits[1], source.Center, uMaj, true));
                    }
                    catch (M2ModelException) { throw; }
                    catch (Exception ex)
                    {
                        throw new M2ModelException("UNSUPPORTED_SOURCE",
                            "Edge-on ellipse extremum refinement failed (" + ex.GetType().Name + ")");
                    }
                    finally { if (eval != IntPtr.Zero) uf.Eval.Free(eval); }
                    folded = (sMin < Math.Min(sStart, sEnd) - ProjectionMm) || (sMax > Math.Max(sStart, sEnd) + ProjectionMm);
                }
                double span = sMax - sMin;
                if (!Ug11P2ReadSupport.IsFinite(span) || span <= ProjectionMm)
                    throw new M2ModelException("DEGENERATE_PROJECTION", "Projected edge-on ellipse length must exceed 1e-6 mm");
                Point3d pStart = new Point3d(cProj.X + sMin * uMaj.X, cProj.Y + sMin * uMaj.Y, cProj.Z + sMin * uMaj.Z);
                Point3d pEnd = new Point3d(cProj.X + sMax * uMaj.X, cProj.Y + sMax * uMaj.Y, cProj.Z + sMax * uMaj.Z);
                double foldedEllLen = folded ? ProjectionEvaluatorProjectedLength(sourceObj.Object.Tag, plan.SketchNormal) : span;
                return new ProjectionShape
                {
                    Kind = ProjectionShapeKind.Line,
                    Start = pStart,
                    End = pEnd,
                    Length = span,
                    FoldedLength = foldedEllLen,
                    FoldedEdgeOn = folded,
                    SamplePoints = ProjectionSampleLinear(pStart, pEnd, ProjectionSampleCount)
                };
            }

            double projLen = ProjectionParallel(source.Normal, plan.SketchNormal)
                ? source.Length
                : ProjectionEvaluatorProjectedLength(sourceObj.Object.Tag, plan.SketchNormal);
            if (!Ug11P2ReadSupport.IsFinite(projLen) || projLen <= ProjectionMm)
                throw new M2ModelException("DEGENERATE_PROJECTION", "Projected ellipse length must exceed 1e-6 mm");
            if (Math.Abs(sigma1 - sigma2) <= 1e-7)
            {
                double r = 0.5 * (sigma1 + sigma2);
                var circRes = new ProjectionShape
                {
                    Kind = ProjectionShapeKind.Arc,
                    Center = cProj,
                    Radius = r,
                    X = uMaj,
                    Y = uMin,
                    Normal = plan.SketchNormal,
                    Length = projLen,
                    Circle = source.Periodic,
                    Periodic = source.Periodic
                };
                if (source.Periodic)
                {
                    circRes.Angle = 0;
                    circRes.Sweep = FullTurn;
                }
                else
                {
                    Point3d p0 = projSamples[0], pMid = projSamples[projSamples.Length / 2], p1 = projSamples[projSamples.Length - 1];
                    double a0 = Math.Atan2(Ug11Dot(new Vector3d(p0.X - cProj.X, p0.Y - cProj.Y, p0.Z - cProj.Z), uMin),
                        Ug11Dot(new Vector3d(p0.X - cProj.X, p0.Y - cProj.Y, p0.Z - cProj.Z), uMaj));
                    double aMid = Math.Atan2(Ug11Dot(new Vector3d(pMid.X - cProj.X, pMid.Y - cProj.Y, pMid.Z - cProj.Z), uMin),
                        Ug11Dot(new Vector3d(pMid.X - cProj.X, pMid.Y - cProj.Y, pMid.Z - cProj.Z), uMaj));
                    double a1 = Math.Atan2(Ug11Dot(new Vector3d(p1.X - cProj.X, p1.Y - cProj.Y, p1.Z - cProj.Z), uMin),
                        Ug11Dot(new Vector3d(p1.X - cProj.X, p1.Y - cProj.Y, p1.Z - cProj.Z), uMaj));
                    double ccw = ProjectionPositiveMod(a1 - a0, FullTurn);
                    double cw = -(FullTurn - ccw);
                    double measuredSweep = projLen / r;
                    double[] cands = ccw <= ProjectionRad
                        ? new[] { ccw, -ccw, FullTurn, -FullTurn }
                        : new[] { ccw, cw };
                    double bestSweep = ccw;
                    double bestErr = Double.PositiveInfinity;
                    foreach (double cand in cands)
                    {
                        if (Math.Abs(cand) <= ProjectionRad) continue;
                        double err = Math.Abs(Math.Abs(cand) - measuredSweep);
                        bool containsMid = ProjectionSweepContainsAngle(a0, cand, aMid);
                        double score = err + (containsMid ? 0.0 : 10.0);
                        if (score < bestErr) { bestErr = score; bestSweep = cand; }
                    }
                    circRes.Angle = a0;
                    circRes.Sweep = bestSweep;
                }
                circRes.Start = circRes.At(0);
                circRes.End = circRes.At(1);
                circRes.Circle = source.Periodic ||
                    (Math.Abs(Math.Abs(circRes.Sweep) - FullTurn) <= ProjectionRad &&
                     ProjectionDistance(circRes.Start, circRes.End) <= ProjectionMm);
                circRes.Periodic = circRes.Circle;
                circRes.SamplePoints = ProjectionSampleArc(circRes, ProjectionSampleCount);
                return circRes;
            }

            return new ProjectionShape
            {
                Kind = ProjectionShapeKind.Ellipse,
                Center = cProj,
                MajorRadius = sigma1,
                MinorRadius = sigma2,
                X = uMaj,
                Y = uMin,
                Normal = plan.SketchNormal,
                Periodic = source.Periodic,
                Start = projSamples[0],
                End = projSamples[projSamples.Length - 1],
                Length = projLen,
                SamplePoints = projSamples
            };
        }

        // General Spline / evaluable solid edge projection.
        Point3d[] splineProj = source.SamplePoints.Select(p => ProjectionPoint(plan, p)).ToArray();
        double polyLen = ProjectionPolylineLength(splineProj);
        double maxSpread = 0;
        for (int i = 1; i < splineProj.Length; i++)
            maxSpread = Math.Max(maxSpread, ProjectionDistance(splineProj[0], splineProj[i]));
        if (!Ug11P2ReadSupport.IsFinite(polyLen) || polyLen <= ProjectionMm || maxSpread <= ProjectionMm)
            throw new M2ModelException("DEGENERATE_PROJECTION", "Projected curve degenerated to a point");
        double exactLen = ProjectionSamplesPlanarParallel(source.SamplePoints, plan.SketchNormal)
            ? source.Length
            : ProjectionEvaluatorProjectedLength(sourceObj.Object.Tag, plan.SketchNormal);
        if (!Ug11P2ReadSupport.IsFinite(exactLen) || exactLen <= ProjectionMm)
            throw new M2ModelException("DEGENERATE_PROJECTION", "Projected curve length must exceed 1e-6 mm");
        return new ProjectionShape
        {
            Kind = ProjectionShapeKind.Spline,
            Periodic = source.Periodic,
            Start = splineProj[0],
            End = splineProj[splineProj.Length - 1],
            Length = exactLen,
            SamplePoints = splineProj
        };
    }

    private static Vector3d ProjectionAxis(double[] v) { return new Vector3d(v[0], v[1], v[2]); }
    private static List<object> ProjectionVector(Vector3d v) { return Ug11P2ReadSupport.VectorList(v.X, v.Y, v.Z); }

    private static bool ProjectionFinite(Point3d p)
    {
        return Ug11P2ReadSupport.IsFinite(p.X) && Ug11P2ReadSupport.IsFinite(p.Y) && Ug11P2ReadSupport.IsFinite(p.Z);
    }

    private static double ProjectionDistance(Point3d a, Point3d b)
    {
        return Ug11PatternVectorLength(new Vector3d(a.X - b.X, a.Y - b.Y, a.Z - b.Z));
    }

    private static Vector3d ProjectionUnit(Vector3d v)
    {
        double length = Ug11PatternVectorLength(v);
        if (!Ug11P2ReadSupport.IsFinite(length) || length <= 0)
            throw new M2ModelException("UNSUPPORTED_SOURCE", "Invalid circular axis");
        return new Vector3d(v.X / length, v.Y / length, v.Z / length);
    }

    private static bool ProjectionParallel(Vector3d a, Vector3d b)
    {
        return Ug11PatternVectorLength(Ug11P2ReadSupport.Cross(a, b)) <= Math.Sin(ProjectionRad);
    }

    private static Vector3d ProjectionPlanarAxis(Vector3d v, Vector3d n)
    {
        double k = Ug11Dot(v, n);
        return ProjectionUnit(new Vector3d(v.X - k * n.X, v.Y - k * n.Y, v.Z - k * n.Z));
    }

    private static Point3d ProjectionPoint(Ug11SketchProjectionPlan plan, Point3d p)
    {
        Point3d o = plan.SketchOrigin;
        Vector3d n = plan.SketchNormal;
        // SketchProjectBuilder always projects orthogonally along the target Sketch normal.
        double t = Ug11Dot(new Vector3d(o.X - p.X, o.Y - p.Y, o.Z - p.Z), n);
        var point = new Point3d(p.X + t * n.X, p.Y + t * n.Y, p.Z + t * n.Z);
        if (!ProjectionFinite(point)) throw new M2ModelException("UNSUPPORTED_SOURCE", "Non-finite projection");
        return point;
    }

    private static List<object> ProjectionSampleRecords(Point3d[] samples, int stride)
    {
        var list = new List<object>();
        if (samples == null || samples.Length == 0) return list;
        for (int i = 0; i < samples.Length; i += stride)
            list.Add(Ug11P2ReadSupport.PointList(samples[i]));
        if ((samples.Length - 1) % stride != 0)
            list.Add(Ug11P2ReadSupport.PointList(samples[samples.Length - 1]));
        return list;
    }

    private static Record ProjectionShapeRecord(ProjectionShape shape)
    {
        var record = new Record {
            { "start_world_mm", Ug11P2ReadSupport.PointList(shape.Start) },
            { "end_world_mm", Ug11P2ReadSupport.PointList(shape.End) }, { "length_mm", shape.Length }
        };
        if (shape.Kind == ProjectionShapeKind.Line && shape.FoldedEdgeOn)
            record["folded_edge_on"] = true;
        if (shape.IsArc)
        {
            record["center_world_mm"] = Ug11P2ReadSupport.PointList(shape.Center);
            record["radius_mm"] = shape.Radius;
            record["axis_x_world"] = ProjectionVector(shape.X);
            record["axis_y_world"] = ProjectionVector(shape.Y);
            record["plane_normal_world"] = ProjectionVector(shape.Normal);
            record["start_angle_rad"] = shape.Angle;
            record["end_angle_rad"] = shape.Angle + shape.Sweep;
            record["directed_sweep_rad"] = shape.Sweep;
            record["sweep_rad"] = Math.Abs(shape.Sweep);
            record["periodic"] = shape.Circle;
        }
        else if (shape.IsEllipse)
        {
            record["center_world_mm"] = Ug11P2ReadSupport.PointList(shape.Center);
            record["major_radius_mm"] = shape.MajorRadius;
            record["minor_radius_mm"] = shape.MinorRadius;
            record["major_axis_world"] = ProjectionVector(shape.X);
            record["minor_axis_world"] = ProjectionVector(shape.Y);
            record["plane_normal_world"] = ProjectionVector(shape.Normal);
            record["periodic"] = shape.Periodic;
            record["sample_points_world_mm"] = ProjectionSampleRecords(shape.SamplePoints, ProjectionPreviewStride);
        }
        else if (shape.IsSpline)
        {
            record["periodic"] = shape.Periodic;
            record["sample_points_world_mm"] = ProjectionSampleRecords(shape.SamplePoints, ProjectionPreviewStride);
        }
        return record;
    }

    private static Record ProjectionExpected(Ug11SketchProjectionPlan plan, ProjectionSource source)
    {
        var record = ProjectionShapeRecord(source.Expected);
        record["source_id"] = source.Id;
        record["source_tag"] = source.Tag;
        record["output_type"] = source.Expected.GeometryTypeName;
        Vector3d x = source.Expected.X;
        if (source.Expected.IsArc)
            record["axis_x_target_local"] = Ug11P2ReadSupport.VectorList(Ug11Dot(x, plan.SketchXAxis),
                Ug11Dot(x, plan.SketchYAxis), Ug11Dot(x, plan.SketchNormal));
        else if (source.Expected.IsEllipse)
            record["major_axis_target_local"] = Ug11P2ReadSupport.VectorList(Ug11Dot(x, plan.SketchXAxis),
                Ug11Dot(x, plan.SketchYAxis), Ug11Dot(x, plan.SketchNormal));
        return record;
    }

    private static Record ProjectionRecords(Ug11SketchProjectionPlan plan, ProjectionSource[] sources, bool preview)
    {
        var records = new List<object>();
        foreach (var source in sources)
        {
            var record = ProjectionShapeRecord(source.Original);
            record["tag"] = source.Tag;
            record["object_type"] = source.Object.GetType().Name;
            record["geometry_type"] = source.Original.GeometryTypeName;
            record["source_feature_parent_tags"] = Ug11P2ReadSupport.ObjectStrings(source.Parents.OrderBy(t => t, StringComparer.Ordinal));
            if (preview)
            {
                record["journal_id"] = source.Id;
                record["body_id"] = source.BodyId;
                record["source_sketch_id"] = source.SketchId;
                record["source_feature_parent_ids"] = Ug11P2ReadSupport.ObjectStrings(source.Parents.Select(t =>
                    Ug11P2ReadSupport.RequiredJournalId(plan.FeatureStatesBefore[t].Native, "source feature"))
                    .OrderBy(id => id, StringComparer.Ordinal));
                record["expected_projected_start_world_mm"] = Ug11P2ReadSupport.PointList(source.Expected.Start);
                record["expected_projected_end_world_mm"] = Ug11P2ReadSupport.PointList(source.Expected.End);
                if (source.Expected.IsArc || source.Expected.IsEllipse)
                {
                    Point3d c = source.Expected.Center, o = plan.SketchOrigin;
                    var v = new Vector3d(c.X - o.X, c.Y - o.Y, c.Z - o.Z);
                    record["expected_projected_center_world_mm"] = Ug11P2ReadSupport.PointList(c);
                    record["expected_projected_center_target_local_mm"] = Ug11P2ReadSupport.VectorList(
                        Ug11Dot(v, plan.SketchXAxis), Ug11Dot(v, plan.SketchYAxis), Ug11Dot(v, plan.SketchNormal));
                }
            }
            records.Add(record);
        }
        return new Record { { "count", records.Count }, { "sources", records } };
    }

    private static Dictionary<string, string> ProjectionCurves(Part part)
    {
        var result = new Dictionary<string, string>();
        foreach (Curve curve in part.Curves.ToArray())
        {
            var record = (Record)Ug11P2ReadSupport.BuildSketchGeometry(null, new NXObject[] { curve }, "mm")[0];
            if (!Object.Equals(record["detail_status"], "SUPPORTED"))
                throw new M2ModelException("UNSUPPORTED_PART_GEOMETRY", "Incomplete curve definition for " + curve.Tag);
            record.Remove("journal_id");
            result.Add(curve.Tag.ToString(), M2Json.CanonicalText(record));
        }
        return result;
    }

    private static Dictionary<string, ProjectionFeature> ProjectionFeatures(Part part)
    {
        var result = new Dictionary<string, ProjectionFeature>();
        foreach (Feature feature in part.Features.GetFeatures())
        {
            BodyFeature bf = feature as BodyFeature;
            Body[] bodies = bf == null ? new Body[0] : bf.GetBodies();
            var stable = new Record {
                { "type", feature.FeatureType }, { "suppressed", feature.Suppressed },
                { "bodies", Ug11P2ReadSupport.ObjectStrings(ProjectionTags(bodies).OrderBy(t => t, StringComparer.Ordinal)) },
                { "expressions", Ug11P2ReadSupport.ObjectStrings(feature.GetExpressions().Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal)) }
            };
            result.Add(feature.Tag.ToString(), new ProjectionFeature {
                Native = feature, Signature = M2Json.CanonicalText(stable),
                Parents = ProjectionTags(feature.GetParents()), Children = ProjectionTags(feature.GetChildren())
            });
        }
        return result;
    }

    private static string ProjectionHistory(Dictionary<string, ProjectionFeature> features)
    {
        var records = new Record();
        foreach (var pair in features)
            records.Add(pair.Key, new Record {
                { "signature", pair.Value.Signature },
                { "parents", Ug11P2ReadSupport.ObjectStrings(pair.Value.Parents.OrderBy(t => t, StringComparer.Ordinal)) },
                { "children", Ug11P2ReadSupport.ObjectStrings(pair.Value.Children.OrderBy(t => t, StringComparer.Ordinal)) }
            });
        return M2Json.CanonicalText(records);
    }

    private static bool ProjectionHistoryMatches(Ug11SketchProjectionPlan plan,
        Dictionary<string, ProjectionFeature> current, ProjectionFeature project)
    {
        if (!plan.Request.Associative) return ProjectionHistory(current) == plan.HistoryProjectionBefore;
        if (project == null || project.Children.Count != 0 || project.Parents.Count == 0) return false;
        var sources = new HashSet<string>(plan.Sources.SelectMany(s => s.Parents));
        var support = new HashSet<string>(plan.FeatureStatesBefore[plan.FeatureTag].Parents);
        support.UnionWith(sources);
        // A second CPROJ into the same target sketch depends on the sketch's own support
        // and the new source features, not on unrelated sources from an earlier CPROJ.
        if (!sources.IsSubsetOf(project.Parents) || !project.Parents.IsSubsetOf(support)) return false;
        string projectTag = project.Native.Tag.ToString();
        foreach (var pair in plan.FeatureStatesBefore)
        {
            ProjectionFeature live;
            if (!current.TryGetValue(pair.Key, out live) || live.Signature != pair.Value.Signature) return false;
            if (!live.Parents.SetEquals(pair.Key == plan.FeatureTag ? support : pair.Value.Parents)) return false;
            var children = new HashSet<string>(live.Children);
            if (project.Parents.Contains(pair.Key))
            {
                if (!children.Remove(projectTag)) return false;
            }
            else if (children.Contains(projectTag)) return false;
            if (sources.Contains(pair.Key) && !pair.Value.Children.Contains(plan.FeatureTag)) children.Remove(plan.FeatureTag);
            if (!children.SetEquals(pair.Value.Children)) return false;
        }
        return true;
    }

    private const double ProjectionGeneralMm = 2.0e-3;
    private const double ProjectionPlaneMm = 1.0e-5;

    private static double ProjectionPointToSegmentDist(Point3d p, Point3d a, Point3d b)
    {
        double vx = b.X - a.X, vy = b.Y - a.Y, vz = b.Z - a.Z;
        double wx = p.X - a.X, wy = p.Y - a.Y, wz = p.Z - a.Z;
        double c2 = vx * vx + vy * vy + vz * vz;
        if (c2 <= 1e-24) return ProjectionDistance(p, a);
        double t = (wx * vx + wy * vy + wz * vz) / c2;
        if (t < 0.0) t = 0.0;
        else if (t > 1.0) t = 1.0;
        return ProjectionDistance(p, new Point3d(a.X + t * vx, a.Y + t * vy, a.Z + t * vz));
    }

    private static int ProjectionDenseSampleCount(double length)
    {
        int count = 1 + (int)Math.Ceiling(Math.Max(length, 1.0) / 0.5) * 2;
        if (count < 129) count = 129;
        if (count > 257) count = 257;
        return count;
    }

    private sealed class ProjectionBoundedEval
    {
        internal IntPtr Handle;
        internal double U0, U1;
        internal bool Periodic;
        internal Point3d PStart, PEnd;
    }

    private static ProjectionBoundedEval OpenBoundedEval(UFSession uf, Tag objTag)
    {
        IntPtr eval = IntPtr.Zero;
        try
        {
            uf.Eval.Initialize2(objTag, out eval);
            if (eval == IntPtr.Zero) return null;
            double[] limits = new double[2];
            uf.Eval.AskLimits(eval, limits);
            if (!Ug11P2ReadSupport.IsFinite(limits[0]) || !Ug11P2ReadSupport.IsFinite(limits[1]) || limits[1] <= limits[0])
            {
                uf.Eval.Free(eval);
                return null;
            }
            bool periodic;
            uf.Eval.IsPeriodic(eval, out periodic);
            return new ProjectionBoundedEval
            {
                Handle = eval,
                U0 = limits[0],
                U1 = limits[1],
                Periodic = periodic,
                PStart = ProjectionEvalPoint(uf, eval, limits[0]),
                PEnd = ProjectionEvalPoint(uf, eval, limits[1])
            };
        }
        catch
        {
            if (eval != IntPtr.Zero)
                try { uf.Eval.Free(eval); } catch { }
            return null;
        }
    }

    private static void CloseBoundedEval(UFSession uf, ProjectionBoundedEval be)
    {
        if (be != null && be.Handle != IntPtr.Zero)
        {
            try { uf.Eval.Free(be.Handle); } catch { }
            be.Handle = IntPtr.Zero;
        }
    }

    // Clamp UF_EVAL_evaluate_closest_point to the physical trimmed parameter limits [U0, U1]
    // so truncated lines/conics cannot report 0 distance to points on their unbounded extensions.
    private static double ProjectionEvalClosestDist(UFSession uf, ProjectionBoundedEval be, Point3d query)
    {
        double[] refPt = new double[] { query.X, query.Y, query.Z };
        double parm;
        double[] closest = new double[3];
        uf.Eval.EvaluateClosestPoint(be.Handle, refPt, out parm, closest);
        if (be.Periodic || (parm >= be.U0 - 1e-12 && parm <= be.U1 + 1e-12))
            return ProjectionDistance(query, new Point3d(closest[0], closest[1], closest[2]));
        return Math.Min(ProjectionDistance(query, be.PStart), ProjectionDistance(query, be.PEnd));
    }

    private static Point3d[] ProjectionSampleTagDense(UFSession uf, Tag objTag, double length)
    {
        ProjectionBoundedEval be = OpenBoundedEval(uf, objTag);
        if (be == null) return null;
        try { return ProjectionSampleEvaluator(uf, be.Handle, be.U0, be.U1, ProjectionDenseSampleCount(length)); }
        catch { return null; }
        finally { CloseBoundedEval(uf, be); }
    }

    private static double ProjectionForwardHausdorff(UFSession uf, Ug11SketchProjectionPlan plan,
        ProjectionSource source, bool projected, Tag actualTag)
    {
        ProjectionShape expected = projected ? source.Expected : source.Original;
        Point3d[] expSamples;
        if (expected.Kind == ProjectionShapeKind.Line)
            expSamples = ProjectionSampleLinear(expected.Start, expected.End, ProjectionDenseSampleCount(expected.Length));
        else
        {
            Point3d[] srcDense = ProjectionSampleTagDense(uf, source.Object.Tag, source.Original.Length);
            if (srcDense == null) return Double.PositiveInfinity;
            if (projected)
            {
                expSamples = new Point3d[srcDense.Length];
                for (int i = 0; i < srcDense.Length; i++) expSamples[i] = ProjectionPoint(plan, srcDense[i]);
            }
            else expSamples = srcDense;
        }
        ProjectionBoundedEval be = OpenBoundedEval(uf, actualTag);
        if (be == null) return Double.PositiveInfinity;
        try
        {
            double maxDist = 0.0;
            for (int i = 0; i < expSamples.Length; i++)
            {
                double d = ProjectionEvalClosestDist(uf, be, expSamples[i]);
                if (!Ug11P2ReadSupport.IsFinite(d)) return Double.PositiveInfinity;
                if (d > maxDist) maxDist = d;
            }
            return maxDist;
        }
        catch { return Double.PositiveInfinity; }
        finally { CloseBoundedEval(uf, be); }
    }

    private static double ProjectionRefinePointDistToProjectedSource(UFSession uf, IntPtr srcEval,
        Ug11SketchProjectionPlan plan, Point3d query, double a, double b)
    {
        const double invPhi = 0.6180339887498949;
        double c = b - invPhi * (b - a);
        double d = a + invPhi * (b - a);
        double fc = ProjectionDistance(query, ProjectionPoint(plan, ProjectionEvalPoint(uf, srcEval, c)));
        double fd = ProjectionDistance(query, ProjectionPoint(plan, ProjectionEvalPoint(uf, srcEval, d)));
        for (int iter = 0; iter < 28; iter++)
        {
            if (fc < fd)
            {
                b = d; d = c; fd = fc;
                c = b - invPhi * (b - a);
                fc = ProjectionDistance(query, ProjectionPoint(plan, ProjectionEvalPoint(uf, srcEval, c)));
            }
            else
            {
                a = c; c = d; fc = fd;
                d = a + invPhi * (b - a);
                fd = ProjectionDistance(query, ProjectionPoint(plan, ProjectionEvalPoint(uf, srcEval, d)));
            }
        }
        return Math.Min(fc, fd);
    }

    private static double ProjectionReverseHausdorff(UFSession uf, Ug11SketchProjectionPlan plan,
        ProjectionSource source, Tag actualTag, double actualLength, bool projected)
    {
        Point3d[] actualSamples = ProjectionSampleTagDense(uf, actualTag, actualLength);
        if (actualSamples == null) return Double.PositiveInfinity;
        ProjectionShape expected = projected ? source.Expected : source.Original;
        if (expected.Kind == ProjectionShapeKind.Line)
        {
            double maxLine = 0.0;
            for (int i = 0; i < actualSamples.Length; i++)
            {
                double d = ProjectionPointToSegmentDist(actualSamples[i], expected.Start, expected.End);
                if (d > maxLine) maxLine = d;
            }
            return maxLine;
        }

        ProjectionBoundedEval srcBe = OpenBoundedEval(uf, source.Object.Tag);
        if (srcBe == null) return Double.PositiveInfinity;
        try
        {
            if (!projected)
            {
                double max3d = 0.0;
                for (int i = 0; i < actualSamples.Length; i++)
                {
                    double d = ProjectionEvalClosestDist(uf, srcBe, actualSamples[i]);
                    if (!Ug11P2ReadSupport.IsFinite(d)) return Double.PositiveInfinity;
                    if (d > max3d) max3d = d;
                }
                return max3d;
            }
            int m = ProjectionDenseSampleCount(source.Original.Length);
            Point3d[] srcSamples = ProjectionSampleEvaluator(uf, srcBe.Handle, srcBe.U0, srcBe.U1, m);
            Point3d[] evalProj = new Point3d[m];
            for (int k = 0; k < m; k++) evalProj[k] = ProjectionPoint(plan, srcSamples[k]);
            double step = (srcBe.U1 - srcBe.U0) / (m - 1);
            double[] dists = new double[m];
            double maxProj = 0.0;
            for (int i = 0; i < actualSamples.Length; i++)
            {
                Point3d q = actualSamples[i];
                double bestD = Double.PositiveInfinity;
                for (int k = 0; k < m; k++)
                {
                    dists[k] = ProjectionDistance(q, evalProj[k]);
                    if (dists[k] < bestD) bestD = dists[k];
                }
                // Refine ALL local minima (not just the single closest discrete sample) so non-convex
                // or self-approaching curves cannot trap refinement on an adjacent branch.
                double refined = bestD;
                for (int k = 0; k < m; k++)
                {
                    bool isLocalMin = (k == 0 || dists[k] <= dists[k - 1]) && (k == m - 1 || dists[k] <= dists[k + 1]);
                    if (!isLocalMin) continue;
                    double lo = k == 0 ? srcBe.U0 : srcBe.U0 + (k - 1) * step;
                    double hi = k == m - 1 ? srcBe.U1 : srcBe.U0 + (k + 1) * step;
                    refined = Math.Min(refined, ProjectionRefinePointDistToProjectedSource(uf, srcBe.Handle, plan, q, lo, hi));
                    if (refined <= 1e-6) break;
                }
                if (refined > maxProj) maxProj = refined;
            }
            return maxProj;
        }
        catch { return Double.PositiveInfinity; }
        finally { CloseBoundedEval(uf, srcBe); }
    }

    private static bool ProjectionSamplesOnTargetPlane(Ug11SketchProjectionPlan plan, Point3d[] samples)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            double d = Math.Abs(Ug11Dot(new Vector3d(
                samples[i].X - plan.SketchOrigin.X,
                samples[i].Y - plan.SketchOrigin.Y,
                samples[i].Z - plan.SketchOrigin.Z), plan.SketchNormal));
            if (d > ProjectionPlaneMm) return false;
        }
        return true;
    }

    private static bool ProjectionMatchesAnalytic(ProjectionShape expected, ProjectionShape actual)
    {
        if (expected.IsArc != actual.IsArc || Math.Abs(expected.Length - actual.Length) > ProjectionMm) return false;
        if (expected.IsArc)
        {
            if (expected.Circle != actual.Circle || ProjectionDistance(expected.Center, actual.Center) > ProjectionMm ||
                !ProjectionParallel(expected.Normal, actual.Normal) || Math.Abs(expected.Radius - actual.Radius) > ProjectionMm ||
                Math.Abs(Math.Abs(expected.Sweep) - Math.Abs(actual.Sweep)) > ProjectionRad) return false;
            // Full circles have no distinguished seam.
            if (expected.Circle) return true;
        }
        foreach (bool reverse in new[] { false, true })
        {
            if (ProjectionDistance(expected.Start, reverse ? actual.End : actual.Start) > ProjectionMm ||
                ProjectionDistance(expected.End, reverse ? actual.Start : actual.End) > ProjectionMm) continue;
            if (!expected.IsArc || new[] { 0.25, 0.5, 0.75 }.All(t =>
                ProjectionDistance(expected.At(t), actual.At(reverse ? 1 - t : t)) <= ProjectionMm)) return true;
        }
        return false;
    }

    private static bool ProjectionIsStrictAnalyticSource(ProjectionSource source, bool projected)
    {
        ProjectionShape expected = projected ? source.Expected : source.Original;
        if (expected.FoldedEdgeOn) return false;
        if (source.Original.Kind == ProjectionShapeKind.Line) return true;
        return source.Original.Kind == ProjectionShapeKind.Arc && expected.Kind == ProjectionShapeKind.Arc;
    }

    private static bool ProjectionMatchesOne(Ug11SketchProjectionPlan plan, ProjectionSource source,
        ProjectionShape actual, NXObject actualObj, bool projected)
    {
        UFSession uf = UFSession.GetUFSession();
        ProjectionShape expected = projected ? source.Expected : source.Original;
        if (projected)
        {
            Point3d[] denseActual = ProjectionSampleTagDense(uf, actualObj.Tag, actual.Length);
            if (denseActual == null || !ProjectionSamplesOnTargetPlane(plan, denseActual)) return false;
        }

        // Preserve strict 1e-6 mm / 1e-7 rad analytic checks for true straight Lines and parallel Arcs.
        if (source.Original.Kind == ProjectionShapeKind.Line)
            return actual.Kind == ProjectionShapeKind.Line && ProjectionMatchesAnalytic(expected, actual);
        if (!expected.FoldedEdgeOn && expected.Kind == ProjectionShapeKind.Arc && actual.Kind == ProjectionShapeKind.Arc)
            return ProjectionMatchesAnalytic(expected, actual);
        if (!expected.FoldedEdgeOn && expected.Kind == ProjectionShapeKind.Line && actual.Kind == ProjectionShapeKind.Line)
            return ProjectionMatchesAnalytic(expected, actual);

        // Symmetric curve-type guards: disallow Line <-> Arc substitutions.
        if (!expected.FoldedEdgeOn &&
            ((expected.Kind == ProjectionShapeKind.Line && actual.Kind == ProjectionShapeKind.Arc) ||
             (expected.Kind == ProjectionShapeKind.Arc && actual.Kind == ProjectionShapeKind.Line)))
            return false;

        double tol = ProjectionGeneralMm;
        if (expected.Kind == ProjectionShapeKind.Ellipse && actual.Kind == ProjectionShapeKind.Ellipse)
        {
            if (expected.Periodic != actual.Periodic ||
                ProjectionDistance(expected.Center, actual.Center) > tol ||
                Math.Abs(expected.MajorRadius - actual.MajorRadius) > tol ||
                Math.Abs(expected.MinorRadius - actual.MinorRadius) > tol ||
                Ug11PatternVectorLength(Ug11P2ReadSupport.Cross(expected.Normal, actual.Normal)) > 1e-5)
                return false;
        }

        double fwd = ProjectionForwardHausdorff(uf, plan, source, projected, actualObj.Tag);
        if (fwd > tol) return false;
        double rev = ProjectionReverseHausdorff(uf, plan, source, actualObj.Tag, actual.Length, projected);
        if (rev > tol) return false;

        if (!expected.FoldedEdgeOn)
        {
            if (expected.Periodic)
            {
                if (ProjectionDistance(actual.Start, actual.End) > tol) return false;
            }
            else
            {
                bool fwdEnds = ProjectionDistance(expected.Start, actual.Start) <= tol && ProjectionDistance(expected.End, actual.End) <= tol;
                bool revEnds = ProjectionDistance(expected.Start, actual.End) <= tol && ProjectionDistance(expected.End, actual.Start) <= tol;
                if (!fwdEnds && !revEnds) return false;
            }
            if (Math.Abs(actual.Length - expected.Length) > Math.Max(tol, 1e-3 * expected.Length)) return false;
        }
        else
        {
            // Folded edge-on projections must match either the deduplicated shadow span or the full folded arc length.
            bool matchesSpan = Math.Abs(actual.Length - expected.Length) <= Math.Max(tol, 1e-3 * expected.Length);
            bool matchesFolded = expected.FoldedLength > ProjectionMm &&
                Math.Abs(actual.Length - expected.FoldedLength) <= Math.Max(tol, 1e-3 * expected.FoldedLength);
            if (!matchesSpan && !matchesFolded) return false;
        }
        return true;
    }

    private static bool ProjectionMatchesAll(Ug11SketchProjectionPlan plan, ProjectionSource[] sources,
        NXObject[] outputs, bool projected)
    {
        if (outputs.Length < sources.Length || outputs.Any(o => !(o is Curve)) ||
            ProjectionTags(outputs).Count != outputs.Length) return false;
        var actual = new ProjectionShape[outputs.Length];
        for (int i = 0; i < outputs.Length; i++)
        {
            try { actual[i] = ProjectionReadShape(outputs[i]); }
            catch (M2ModelException) { return false; }
        }

        if (outputs.Length == sources.Length)
        {
            bool[,] edges = new bool[sources.Length, outputs.Length];
            for (int left = 0; left < sources.Length; left++)
                for (int right = 0; right < outputs.Length; right++)
                    edges[left, right] = ProjectionMatchesOne(plan, sources[left], actual[right], outputs[right], projected);
            int[] pairExpected = new int[sources.Length];
            int[] pairOutput = new int[outputs.Length];
            int[] distance = new int[sources.Length];
            for (int i = 0; i < pairExpected.Length; i++) pairExpected[i] = -1;
            for (int i = 0; i < pairOutput.Length; i++) pairOutput[i] = -1;
            int matched = 0;
            while (PatternMatchingBreadthFirst(edges, pairExpected, pairOutput, distance))
                for (int left = 0; left < pairExpected.Length; left++)
                    if (pairExpected[left] < 0 && PatternMatchingDepthFirst(left, edges, pairExpected, pairOutput, distance)) matched++;
            return matched == sources.Length;
        }

        // Many-to-one split matching (only for non-analytic sources; strict analytic Line / parallel Arc sources
        // always require an exact 1-to-1 match, outputs are partitioned exclusively, and length sums are bounded).
        var usedOutput = new bool[outputs.Length];
        var assigned = new List<int>[sources.Length];
        for (int i = 0; i < sources.Length; i++) assigned[i] = new List<int>();

        // Phase 1: strictly match all analytic sources 1-to-1 first so mixed batches never downgrade them.
        var analyticIdx = new List<int>();
        for (int i = 0; i < sources.Length; i++)
            if (ProjectionIsStrictAnalyticSource(sources[i], projected)) analyticIdx.Add(i);
        if (analyticIdx.Count == sources.Length) return false;
        if (analyticIdx.Count > 0)
        {
            bool[,] aEdges = new bool[analyticIdx.Count, outputs.Length];
            for (int a = 0; a < analyticIdx.Count; a++)
                for (int j = 0; j < outputs.Length; j++)
                    aEdges[a, j] = ProjectionMatchesOne(plan, sources[analyticIdx[a]], actual[j], outputs[j], projected);
            int[] pL = new int[analyticIdx.Count];
            int[] pR = new int[outputs.Length];
            int[] dist = new int[analyticIdx.Count];
            for (int i = 0; i < pL.Length; i++) pL[i] = -1;
            for (int i = 0; i < pR.Length; i++) pR[i] = -1;
            int aMatched = 0;
            while (PatternMatchingBreadthFirst(aEdges, pL, pR, dist))
                for (int a = 0; a < pL.Length; a++)
                    if (pL[a] < 0 && PatternMatchingDepthFirst(a, aEdges, pL, pR, dist)) aMatched++;
            if (aMatched != analyticIdx.Count) return false;
            for (int a = 0; a < analyticIdx.Count; a++)
            {
                assigned[analyticIdx[a]].Add(pL[a]);
                usedOutput[pL[a]] = true;
            }
        }

        // Phase 2: exclusively assign every remaining output curve to its unique matching general source.
        UFSession uf = UFSession.GetUFSession();
        for (int j = 0; j < outputs.Length; j++)
        {
            if (usedOutput[j]) continue;
            if (projected)
            {
                Point3d[] denseOut = ProjectionSampleTagDense(uf, outputs[j].Tag, actual[j].Length);
                if (denseOut == null || !ProjectionSamplesOnTargetPlane(plan, denseOut)) return false;
            }
            int owner = -1;
            double bestRev = Double.PositiveInfinity;
            for (int i = 0; i < sources.Length; i++)
            {
                if (ProjectionIsStrictAnalyticSource(sources[i], projected)) continue;
                double rev = ProjectionReverseHausdorff(uf, plan, sources[i], outputs[j].Tag, actual[j].Length, projected);
                if (rev <= ProjectionGeneralMm)
                {
                    if (owner >= 0 && Math.Abs(rev - bestRev) <= 1e-4) return false;
                    if (rev < bestRev) { bestRev = rev; owner = i; }
                }
            }
            if (owner < 0) return false;
            assigned[owner].Add(j);
            usedOutput[j] = true;
        }

        // Phase 3: verify full bounded forward coverage and strict total-length budget for each general source.
        for (int i = 0; i < sources.Length; i++)
        {
            if (ProjectionIsStrictAnalyticSource(sources[i], projected)) continue;
            if (assigned[i].Count == 0) return false;
            ProjectionShape exp = projected ? sources[i].Expected : sources[i].Original;
            double totalLen = assigned[i].Sum(idx => actual[idx].Length);
            double lenTol = Math.Max(ProjectionGeneralMm * assigned[i].Count, 1e-3 * exp.Length);
            bool lenOk = Math.Abs(totalLen - exp.Length) <= lenTol ||
                (exp.FoldedEdgeOn && exp.FoldedLength > ProjectionMm &&
                 Math.Abs(totalLen - exp.FoldedLength) <= Math.Max(ProjectionGeneralMm * assigned[i].Count, 1e-3 * exp.FoldedLength));
            if (!lenOk) return false;

            Point3d[] expSamples;
            if (exp.Kind == ProjectionShapeKind.Line)
                expSamples = ProjectionSampleLinear(exp.Start, exp.End, ProjectionDenseSampleCount(exp.Length));
            else
            {
                Point3d[] srcDense = ProjectionSampleTagDense(uf, sources[i].Object.Tag, sources[i].Original.Length);
                if (srcDense == null) return false;
                if (projected)
                {
                    expSamples = new Point3d[srcDense.Length];
                    for (int k = 0; k < srcDense.Length; k++) expSamples[k] = ProjectionPoint(plan, srcDense[k]);
                }
                else expSamples = srcDense;
            }
            var evals = new ProjectionBoundedEval[assigned[i].Count];
            try
            {
                for (int k = 0; k < assigned[i].Count; k++)
                {
                    evals[k] = OpenBoundedEval(uf, outputs[assigned[i][k]].Tag);
                    if (evals[k] == null) return false;
                }
                for (int p = 0; p < expSamples.Length; p++)
                {
                    double minDist = Double.PositiveInfinity;
                    for (int k = 0; k < evals.Length; k++)
                    {
                        double d = ProjectionEvalClosestDist(uf, evals[k], expSamples[p]);
                        if (d < minDist) minDist = d;
                    }
                    if (!Ug11P2ReadSupport.IsFinite(minDist) || minDist > ProjectionGeneralMm) return false;
                }
            }
            catch { return false; }
            finally
            {
                for (int k = 0; k < evals.Length; k++) CloseBoundedEval(uf, evals[k]);
            }
        }
        return true;
    }

    // Use the same preservation criteria before activation and after undo.
    private static Dictionary<string, bool> ProjectionBaseline(Part part, Ug11SketchProjectionPlan plan,
        Record captured, ProjectionSource[] sources)
    {
        Dictionary<string, double?> volumes;
        string canonical = Ug11InventoryRevision.SemanticProjection(captured, out volumes);
        var checks = new Dictionary<string, bool>();
        checks["semantic_state"] = canonical == plan.CanonicalBefore && Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumes);
        checks["geometry"] = Ug11CornerGeometryMapsEqual(plan.GeometryBefore, CaptureUg11CornerGeometry(part));
        checks["constraints"] = Ug11OffsetConstraintMapsEqual(plan.ConstraintsBefore, CaptureAllUg11OffsetConstraints(part));
        checks["frames"] = Ug11OffsetStringMapsEqual(plan.FramesBefore, CaptureAllUg11OffsetFrames(part));
        checks["reference_status"] = Ug11OffsetIntMapsEqual(plan.ReferenceStatesBefore,
            CaptureAllUg11OffsetReferenceStates(part, UFSession.GetUFSession()));
        checks["bodies"] = StringDictionariesEqual(plan.BodySignaturesBefore, Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(part));
        checks["features"] = Ug11FeatureTagsMatch(plan.FeatureTagsBefore, CaptureUg11FeatureTags(part)) &&
            ProjectionHistory(ProjectionFeatures(part)) == plan.HistoryProjectionBefore;
        checks["expressions"] = M2Json.CanonicalText(captured["expressions"]) == plan.ExpressionsBefore;
        checks["sources"] = M2Json.CanonicalText(ProjectionRecords(plan, sources, false)) == plan.SourceSnapshotBefore;
        checks["curve_inventory"] = StringDictionariesEqual(plan.CurveInventoryBefore, ProjectionCurves(part));
        checks["part_helpers"] = PatternHelperTagInventoriesEqual(plan.PartHelperTagsBefore, CaptureUg11PatternPartHelperTags(part));
        return checks;
    }

    private M3ExecutionResult ExecuteUg11SketchProjectionPlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        Ug11SketchProjectionPlan plan = prepared == null ? null : prepared.AdapterState as Ug11SketchProjectionPlan;
        if (plan == null || prepared.Kind != "edit_sketch_projection")
            return Ug11CornerExec("UNCHANGED", binding == null ? null : binding.RevisionId, null,
                "INVALID_PLAN", "sketch projection plan has no retained UG11 adapter state");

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
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_BINDING", bindingReason ?? "binding changed");
        if (plan.Applied || !String.Equals(plan.RevisionId, prepared.RevisionId, StringComparison.Ordinal) ||
            !String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "sketch projection plan is stale or already applied");

        NXObject[] sourceObjects;
        UFSession uf = UFSession.GetUFSession();
        try
        {
            Ug11WriteScope.Validate(state.Session, state.Part);
            if (state.Session.ActiveSketch != null)
                return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "NX_BUSY", "a sketch is active");

            Record current = Capture(binding, state);
            if (binding.RevisionId != plan.RevisionId)
                return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "Model revision changed");
            Sketch sketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
            if (sketch.Tag.ToString() != plan.SketchTag || sketch.Feature == null ||
                sketch.Feature.Tag.ToString() != plan.FeatureTag)
                return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "Target sketch identity changed");
            plan.Sketch = sketch;
            var sources = ProjectionSources(state.Part, plan, true);
            var baseline = ProjectionBaseline(state.Part, plan, current, sources);
            foreach (var check in baseline)
                if (!check.Value)
                    return Ug11CornerExec("UNCHANGED", binding.RevisionId, null,
                        check.Key == "bodies" ? "STALE_GEOMETRY" : "STALE_PLAN", check.Key + " changed after preparation");
            sourceObjects = sources.Select(s => s.Object).ToArray();
            plan.DirtyBefore = uf.Part.IsModified(state.Part.Tag);
            plan.ObjectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf);
        }
        catch (M2ModelException ex)
        {
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "MODEL_READ_FAILED",
                "precondition revalidation failed (" + ex.GetType().Name + ")");
        }

        Session.UndoMarkId mark;
        try { mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible, "UG11 sketch projection"); }
        catch (Exception ex)
        {
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "UNDO_MARK_FAILED",
                "could not set NX undo mark (" + ex.GetType().Name + ")");
        }

        bool updateCalled = false;
        bool retainMark = true;
        plan.NativeOperationEvidence = new Record(StringComparer.Ordinal);
        plan.NativeOperationEvidence["native_operation_called"] = false;
        try
        {
            plan.Sketch.Activate(Sketch.ViewReorient.False);
            plan.NativeOperationEvidence["native_operation_called"] = true;
            var native = V2SketchProjectionFactory.Execute(state.Part, plan.Sketch, sourceObjects, plan.Request.Associative);
            plan.NativeOperationEvidence["factory"] = native.Evidence;
            plan.OutputCurveTags = native.OutputCurves.Select(o => o.Tag.ToString()).ToArray();
            plan.Sketch.Update();
            plan.Sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
            if (state.Session.ActiveSketch != null)
                throw new M2ModelException("UPDATE_FAILED", "Sketch remained active after projection");
            updateCalled = true;
            int updateErrors = state.Session.UpdateManager.DoUpdate(mark);
            plan.NativeOperationEvidence["update_error_count"] = updateErrors;
            if (updateErrors != 0)
                throw new M2ModelException("UPDATE_FAILED", "NX update reported errors after sketch projection");

            Record checks;
            Record measured = new Record(StringComparer.Ordinal);
            plan.AppliedEvidence = measured;
            if (!ReadUg11SketchProjection(binding, state, plan, measured, out checks))
                throw new M2ModelException("PROJECTION_VERIFY_FAILED", "native projection or preserved model state did not match the prepared plan");

            Record result = BuildUg11SketchProjectionResult(plan, binding.RevisionId, "APPLIED", true, measured);
            plan.Execution = Ug11CornerExec("APPLIED", binding.RevisionId, result, null, null);
            plan.Applied = true;
            retainMark = false;
            return plan.Execution;
        }
        catch (Exception ex)
        {
            plan.NativeOperationEvidence["native_exception_type"] = ex.GetType().FullName;
            plan.NativeOperationEvidence["native_exception_message"] = ex.Message ?? ex.GetType().Name;
            M3ExecutionResult restored = RestoreUg11SketchProjectionPlan(binding, state, plan, mark, ex, updateCalled);
            if (restored.State == "ROLLED_BACK" || restored.State == "UNCHANGED") retainMark = false;
            plan.Execution = restored;
            return restored;
        }
        finally
        {
            if (!retainMark)
            {
                try { state.Session.DeleteUndoMark(mark, null); }
                catch (Exception cleanup)
                {
                    // The returned object is shared with the caller. Never report
                    // success or a clean rollback if mark cleanup is uncertain.
                    plan.Applied = false;
                    if (plan.Execution == null) throw;
                    plan.Execution.State = "UNKNOWN";
                    plan.Execution.ErrorCode = "UNDO_CLEANUP_UNKNOWN";
                    plan.Execution.ErrorMessage = "Undo mark cleanup failed: " + cleanup.GetType().Name;
                    plan.Execution.Result["mutation_state"] = "UNKNOWN";
                    plan.Execution.Result["verified"] = false;
                    plan.Execution.Result["undo_mark_id"] = mark.ToString();
                    plan.Execution.Result["undo_mark_cleanup"] = "unknown";
                }
            }
        }
    }

    private M3VerificationResult VerifyUg11SketchProjectionPlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        Ug11SketchProjectionPlan plan = prepared == null ? null : prepared.AdapterState as Ug11SketchProjectionPlan;
        if (plan == null || !plan.Applied || plan.Execution == null || plan.Execution.State != "APPLIED")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_VERIFICATION_FAILED",
                "sketch projection verification requires an applied plan", "edit_sketch_projection");

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, ex.Code, ex.Message, "edit_sketch_projection");
        }
        string reason = null;
        if (!Object.ReferenceEquals(state, plan.Owner) || !Object.ReferenceEquals(binding, plan.Binding) ||
            !IsBindingCurrent(binding, out reason))
            return Ug11VerifyFailure(binding.RevisionId, "STALE_BINDING", reason ?? "binding changed", "edit_sketch_projection");
        if (state.Session.ActiveSketch != null)
            return Ug11VerifyFailure(binding.RevisionId, "UG11_VERIFICATION_FAILED", "a sketch is currently active", "edit_sketch_projection");

        UFSession uf = UFSession.GetUFSession();
        bool dirtyBeforeVerify;
        try { dirtyBeforeVerify = uf.Part.IsModified(state.Part.Tag); }
        catch (Exception ex)
        {
            throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "could not read modified state before verification (" + ex.GetType().Name + ")");
        }

        Record checks;
        Record measured = new Record(StringComparer.Ordinal);
        bool verified;
        try
        {
            Ug11WriteScope.Validate(state.Session, state.Part);
            verified = ReadUg11SketchProjection(binding, state, plan, measured, out checks);
        }
        catch (Exception ex)
        {
            M2ModelException model = ex as M2ModelException;
            if (model != null && model.Code == "M3_ANALYSIS_STATE_UNKNOWN") throw;
            verified = false;
            checks = new Record(StringComparer.Ordinal);
            measured["verification_exception_type"] = ex.GetType().FullName;
            measured["verification_exception_message"] = ex.Message ?? ex.GetType().Name;
        }
        finally
        {
            bool dirtyAfterVerify;
            try { dirtyAfterVerify = uf.Part.IsModified(state.Part.Tag); }
            catch (Exception ex)
            {
                throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "could not read modified state after verification (" + ex.GetType().Name + ")");
            }
            if (dirtyAfterVerify != dirtyBeforeVerify)
                throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "verification unexpectedly modified part dirty state");
        }

        Record result = BuildUg11SketchProjectionResult(plan, binding.RevisionId,
            plan.Execution.State, verified, measured);
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = result,
            ErrorCode = verified ? null : "PROJECTION_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Live UG11 sketch projection readback did not match the applied plan."
        };
    }

    private M3ExecutionResult RestoreUg11SketchProjectionPlan(M2ModelBinding binding, State state,
        Ug11SketchProjectionPlan plan, Session.UndoMarkId mark, Exception opEx, bool updateCalled)
    {
        Record restore = new Record(StringComparer.Ordinal);
        restore["native_operation_called"] = plan.NativeOperationEvidence["native_operation_called"];
        restore["exception_type"] = opEx.GetType().FullName;
        M2ModelException modelEx = opEx as M2ModelException;
        string code = modelEx != null ? modelEx.Code : "NATIVE_PROJECTION_FAILED";
        restore["exception_code"] = code;
        restore["exception_message"] = opEx.Message ?? opEx.GetType().Name;
        restore["update_call"] = updateCalled;

        try
        {
            if (state.Session.ActiveSketch != null && state.Session.ActiveSketch.Tag == plan.Sketch.Tag)
                state.Session.ActiveSketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly);
        }
        catch (Exception ex) { restore["deactivation_exception"] = ex.Message; }

        bool nativeCalled = Boolean.Equals(plan.NativeOperationEvidence["native_operation_called"], true);
        bool restored = false;
        try
        {
            restore["undo_to_mark_succeeded"] = false;
            state.Session.UndoToMark(mark, null);
            restore["undo_to_mark_succeeded"] = true;
            Part part = state.Part;
            UFSession uf = UFSession.GetUFSession();
            bool activeRestored = state.Session.ActiveSketch == null;
            bool dirtyRestored = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
            bool tagsRestored = Ug11P2ReadSupport.SameTagSets(plan.ObjectTagsBefore,
                Ug11P2ReadSupport.SnapshotPartObjectTags(part, uf));
            restore["active_sketch_restored"] = activeRestored;
            restore["dirty_state_restored"] = dirtyRestored;
            restore["object_tags_restored"] = tagsRestored;
            if (activeRestored && dirtyRestored && tagsRestored)
            {
                var baseline = ProjectionBaseline(part, plan, Capture(binding, state), ProjectionSources(part, plan, true));
                foreach (var check in baseline) restore[check.Key + "_restored"] = check.Value;
                restored = baseline.Values.All(value => value);
            }
        }
        catch (Exception ex)
        {
            restore[(bool)restore["undo_to_mark_succeeded"] ? "readback_exception" : "undo_exception"] =
                ex.GetType().Name + ": " + ex.Message;
        }
        string restoredRevision = binding.RevisionId;
        restore["revision_id"] = restoredRevision;
        Record evidence = new Record(StringComparer.Ordinal);
        evidence["native_operation"] = new Record(plan.NativeOperationEvidence, StringComparer.Ordinal);
        evidence["rollback"] = restore;
        if (plan.AppliedEvidence != null) evidence["failed_postcondition"] = plan.AppliedEvidence;

        string stateName = restored ? (nativeCalled ? "ROLLED_BACK" : "UNCHANGED") : "UNKNOWN";
        string finalCode = restored ? code : "SKETCH_PROJECTION_ROLLBACK_UNVERIFIED";
        string message = restored
            ? "UG11 sketch projection failed and Undo verified restoration of prior geometry, constraints, reference states, history, bodies, and dirty state."
            : "UG11 sketch projection failed and Undo could not prove restoration of prior model state.";
        Record result = BuildUg11SketchProjectionResult(plan, restoredRevision, stateName, false, evidence);
        if (!restored)
        {
            result["undo_mark_id"] = mark.ToString();
            result["undo_mark_cleanup"] = "retained";
        }
        return Ug11CornerExec(stateName, restoredRevision, result, finalCode, message);
    }

    private static bool ReadCommittedSectionSources(Part part, Feature projectFeature, Ug11SketchProjectionPlan plan,
        Record relation, List<string> sectionTags)
    {
        // Opening an editing builder marks UG11 parts modified, even without CommitOperation.
        return Ug11P2ReadSupport.ReadWithUndoMark(part, "M3_ANALYSIS_STATE_UNKNOWN", delegate
        {
            SketchProjectBuilder builder = part.Sketches.CreateProjectBuilder(projectFeature);
            var transients = new List<IDisposable>();
            try
            {
                relation["associativity"] = builder.Associativity;
                relation["project_as_dumb_fixed_curves"] = builder.ProjectAsDumbFixedCurves;
                SectionData[] sections;
                builder.Section.GetSectionData(out sections);
                if (sections == null)
                    throw new M2ModelException("PROJECTION_RELATION_UNVERIFIED", "Committed ProjectCurve SectionData returned null");
                transients.AddRange(sections);
                var tags = new List<string>();
                foreach (SectionData section in sections)
                {
                    if (section == null)
                        throw new M2ModelException("PROJECTION_RELATION_UNVERIFIED", "Committed ProjectCurve SectionData contains null");
                    SectionElementData[] elements;
                    section.GetSectionElementsData(out elements);
                    if (elements == null)
                        throw new M2ModelException("PROJECTION_RELATION_UNVERIFIED", "Committed ProjectCurve SectionElementsData returned null");
                    transients.AddRange(elements);
                    foreach (SectionElementData data in elements)
                    {
                        if (data == null)
                            throw new M2ModelException("PROJECTION_RELATION_UNVERIFIED", "Committed ProjectCurve SectionElementData contains null");
                        DisplayableObject element, start, end;
                        Point3d p, q;
                        data.GetSectionElementData1(out element, out start, out p, out end, out q);
                        if (element == null)
                            throw new M2ModelException("PROJECTION_RELATION_UNVERIFIED", "Committed ProjectCurve Section element is null");
                        tags.Add(element.Tag.ToString());
                    }
                }
                NXObject[] outputs;
                builder.Section.GetOutputCurves(out outputs);
                if (outputs == null)
                    throw new M2ModelException("PROJECTION_RELATION_UNVERIFIED", "Committed ProjectCurve Section output curves returned null");
                sectionTags.AddRange(outputs.Select(o => o.Tag.ToString()));
                sectionTags.Sort(StringComparer.Ordinal);
                bool geometry = ProjectionMatchesAll(plan, plan.Sources, outputs, false);
                bool identities = tags.Count == plan.Sources.Length &&
                    new HashSet<string>(tags).SetEquals(plan.Sources.Select(s => s.Tag));
                relation["section_source_tags"] = Ug11P2ReadSupport.ObjectStrings(tags);
                relation["section_output_tags"] = Ug11P2ReadSupport.ObjectStrings(sectionTags);
                relation["section_output_geometry_matches_sources"] = geometry;
                relation["section_sources_match"] = identities;
                return builder.Associativity && !builder.ProjectAsDumbFixedCurves && identities && geometry;
            }
            finally
            {
                Exception disposal = null;
                for (int i = transients.Count - 1; i >= 0; i--)
                    try { transients[i].Dispose(); }
                    catch (Exception ex) { if (disposal == null) disposal = ex; }
                builder.Destroy();
                if (disposal != null) throw disposal;
            }
        });
    }

    private static bool ProjectionHelpersMatch(Part part, Ug11SketchProjectionPlan plan,
        Dictionary<string, List<string>> current)
    {
        var before = plan.PartHelperTagsBefore;
        if (!PatternStringListsEqual(before["axes"], current["axes"]) ||
            !PatternStringListsEqual(before["directions"], current["directions"]) ||
            before["points"].Except(current["points"]).Any()) return false;
        var added = current["points"].Except(before["points"]).ToArray();
        if (added.Length != 1) return added.Length == 0;
        NXOpen.Point point = part.Points.ToArray().FirstOrDefault(p => p != null && p.Tag.ToString() == added[0]);
        return point != null && ProjectionNative(part, point) && !point.IsReference &&
            ProjectionDistance(point.Coordinates, plan.SketchOrigin) <= ProjectionMm;
    }

    private static Record ProjectionConstraintDiff(
        Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> before,
        Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> current)
    {
        var differences = new List<object>();
        foreach (string sketch in before.Keys.Union(current.Keys))
        {
            var a = before.ContainsKey(sketch) ? before[sketch] : new Dictionary<string, Ug11CornerConstraintRecord>();
            var b = current.ContainsKey(sketch) ? current[sketch] : new Dictionary<string, Ug11CornerConstraintRecord>();
            foreach (string tag in a.Keys.Union(b.Keys))
            {
                if (a.ContainsKey(tag) && b.ContainsKey(tag) && a[tag].Signature == b[tag].Signature) continue;
                differences.Add(new Record { { "sketch_tag", sketch }, { "constraint_tag", tag },
                    { "before", a.ContainsKey(tag) ? a[tag].Record : null },
                    { "after", b.ContainsKey(tag) ? b[tag].Record : null } });
            }
        }
        return new Record { { "count_before", CountUg11OffsetConstraints(before) },
            { "count_after", CountUg11OffsetConstraints(current) }, { "differences", differences } };
    }

    private bool ReadUg11SketchProjection(M2ModelBinding binding, State state, Ug11SketchProjectionPlan plan,
        Record measured, out Record checks)
    {
        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        checks = new Record();
        measured["checks"] = checks;
        var captured = Capture(binding, state);
        Dictionary<string, double?> volumes;
        string canonical = Ug11InventoryRevision.SemanticProjection(captured, out volumes);
        var geometry = CaptureUg11CornerGeometry(part);
        Sketch sketch = part.Sketches.ToArray().FirstOrDefault(s => s != null && s.Tag.ToString() == plan.SketchTag);
        bool identity = sketch != null && sketch.Feature != null && sketch.Feature.Tag.ToString() == plan.FeatureTag;
        var delta = sketch == null ? new HashSet<string>() : ProjectionTags(sketch.GetAllGeometry());
        delta.ExceptWith(plan.SketchGeometryTagsBefore);
        var outputs = sketch == null ? new Curve[0] : plan.OutputCurveTags.Select(t => FindUg11SketchGeometryByTag(sketch, t) as Curve).ToArray();
        bool projected = identity && delta.SetEquals(plan.OutputCurveTags) &&
            ProjectionMatchesAll(plan, plan.Sources, outputs, true) &&
            (!plan.Applied || Ug11CornerGeometryMapsEqual(plan.GeometryAfter, geometry));
        checks["projection_geometry"] = Ug11CornerCheck(projected ? "VERIFIED" : "MISMATCH",
            new Record { { "expected_count", plan.Sources.Length }, { "actual_count", delta.Count },
                { "multi_output_split", delta.Count > plan.Sources.Length },
                { "output_curve_tags", Ug11P2ReadSupport.ObjectStrings(delta) } });

        var sources = ProjectionSources(part, plan, true);
        bool unchanged = M2Json.CanonicalText(ProjectionRecords(plan, sources, false)) == plan.SourceSnapshotBefore;
        checks["source_curves"] = Ug11CornerCheck(unchanged ? "VERIFIED" : "MISMATCH",
            new Record { { "preserved", unchanged }, { "count", sources.Length } });
        var constraints = CaptureAllUg11OffsetConstraints(part);
        bool constrained = Ug11OffsetConstraintMapsEqual(plan.ConstraintsBefore, constraints);
        checks["sketch_constraints"] = Ug11CornerCheck(constrained ? "VERIFIED" : "MISMATCH",
            ProjectionConstraintDiff(plan.ConstraintsBefore, constraints));
        var frames = CaptureAllUg11OffsetFrames(part);
        bool aligned = identity && frames[plan.SketchTag] == plan.FramesBefore[plan.SketchTag] &&
            Ug11OffsetStringMapsEqual(plan.FramesBefore, frames);
        checks["sketch_frames"] = Ug11CornerCheck(aligned ? "VERIFIED" : "MISMATCH",
            new Record { { "preserved", aligned } });

        var features = ProjectionFeatures(part);
        var added = features.Where(k => !plan.FeatureStatesBefore.ContainsKey(k.Key)).Select(k => k.Value).ToArray();
        var project = added.Length == 1 && String.Equals(added[0].Native.FeatureType, "CPROJ", StringComparison.OrdinalIgnoreCase) ? added[0] : null;
        var relation = new Record { { "associative", plan.Request.Associative }, { "new_feature_count", added.Length },
            { "projection_feature_tag", project == null ? null : project.Native.Tag.ToString() } };
        var sectionTags = new List<string>();
        bool related = plan.Request.Associative
            ? project != null && ReadCommittedSectionSources(part, project.Native, plan, relation, sectionTags)
            : added.Length == 0;
        related &= !plan.Applied || sectionTags.SequenceEqual(plan.SectionTagsAfter);
        relation["verified"] = related;
        var references = CaptureAllUg11OffsetReferenceStates(part, uf);
        bool active = plan.OutputCurveTags.All(t => references.ContainsKey(t) && references[t] == 1);
        foreach (string tag in plan.OutputCurveTags) references.Remove(tag);
        bool preserved = Ug11OffsetIntMapsEqual(plan.ReferenceStatesBefore, references);
        checks["reference_status"] = Ug11CornerCheck(active && preserved && related ? "VERIFIED" : "MISMATCH",
            new Record { { "native_relation", relation }, { "outputs_active", active }, { "baseline_preserved", preserved } });

        var other = new Dictionary<string, Ug11CornerGeometrySnap>(geometry);
        foreach (string tag in plan.OutputCurveTags) other.Remove(tag);
        var curves = ProjectionCurves(part);
        var allowed = new HashSet<string>(plan.OutputCurveTags);
        allowed.UnionWith(sectionTags.Where(t => curves.ContainsKey(t) && !plan.CurveInventoryBefore.ContainsKey(t)));
        bool curveDelta = allowed.SetEquals(curves.Keys.Except(plan.CurveInventoryBefore.Keys)) &&
            plan.CurveInventoryBefore.All(k => curves.ContainsKey(k.Key) && curves[k.Key] == k.Value) &&
            (!plan.Applied || StringDictionariesEqual(plan.CurveInventoryAfter, curves));
        var helpers = CaptureUg11PatternPartHelperTags(part);
        bool helpersOk = ProjectionHelpersMatch(part, plan, helpers) &&
            (!plan.Applied || PatternHelperTagInventoriesEqual(plan.PartHelperTagsAfter, helpers));
        bool otherOk = Ug11CornerGeometryMapsEqual(plan.GeometryBefore, other);
        var addedCurveTags = curves.Keys.Except(plan.CurveInventoryBefore.Keys).OrderBy(t => t, StringComparer.Ordinal).ToList();
        var allowedCurveTags = allowed.OrderBy(t => t, StringComparer.Ordinal).ToList();
        var pointsAdded = helpers["points"].Except(plan.PartHelperTagsBefore["points"]).OrderBy(t => t, StringComparer.Ordinal).ToList();
        checks["non_target_geometry"] = Ug11CornerCheck(otherOk && curveDelta && helpersOk ? "VERIFIED" : "MISMATCH",
            new Record { { "sketch_geometry_preserved", otherOk }, { "curve_inventory_matches", curveDelta },
                { "helpers_preserved", helpersOk },
                { "actual_new_curve_tags", Ug11P2ReadSupport.ObjectStrings(addedCurveTags) },
                { "allowed_new_curve_tags", Ug11P2ReadSupport.ObjectStrings(allowedCurveTags) },
                { "points_added", Ug11P2ReadSupport.ObjectStrings(pointsAdded) } });

        string history = ProjectionHistory(features);
        bool expressions = M2Json.CanonicalText(captured["expressions"]) == plan.ExpressionsBefore;
        bool dirty = uf.Part.IsModified(part.Tag);
        bool historyMatches = ProjectionHistoryMatches(plan, features, project);
        bool historyOk = historyMatches && expressions && dirty &&
            (!plan.Applied || (history == plan.HistoryProjectionAfter && canonical == plan.CanonicalAfter));
        var historyDetail = new Record { { "expressions_unchanged", expressions }, { "dirty", dirty },
            { "history_graph_matches", historyMatches }, { "preserved", historyOk },
            { "added_feature_types", Ug11P2ReadSupport.ObjectStrings(added.Select(f => f.Native.FeatureType ?? String.Empty)) } };
        if (project != null)
        {
            historyDetail["project_parents"] = Ug11P2ReadSupport.ObjectStrings(project.Parents.OrderBy(t => t, StringComparer.Ordinal));
            historyDetail["project_children"] = Ug11P2ReadSupport.ObjectStrings(project.Children.OrderBy(t => t, StringComparer.Ordinal));
        }
        if (features.ContainsKey(plan.FeatureTag))
            historyDetail["target_parents_after"] = Ug11P2ReadSupport.ObjectStrings(features[plan.FeatureTag].Parents.OrderBy(t => t, StringComparer.Ordinal));
        checks["history"] = Ug11CornerCheck(historyOk ? "VERIFIED" : "MISMATCH", historyDetail);
        bool bodies = Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumes) &&
            StringDictionariesEqual(plan.BodySignaturesBefore, Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(part));
        checks["bodies"] = Ug11CornerCheck(bodies ? "VERIFIED" : "MISMATCH", new Record { { "preserved", bodies } });
        var solver = sketch == null
            ? new Record(StringComparer.Ordinal) { { "status", "MISSING" }, { "degrees_of_freedom", -1 }, { "acceptable", false } }
            : CaptureUg11CornerSketchStatus(sketch);
        solver["status_before"] = plan.SolverStatusBefore;
        solver["dof_before"] = plan.DofBefore;
        checks["sketch_solver_status"] = Ug11CornerCheck((bool)solver["acceptable"] ? "VERIFIED" : "MISMATCH", solver);
        if (!checks.Values.Cast<Record>().All(c => (string)c["status"] == "VERIFIED")) return false;
        if (!plan.Applied)
        {
            plan.OutputCurveIds = outputs.Select(o => Ug11P2ReadSupport.RequiredJournalId(o, "projection output")).ToArray();
            plan.OutputCurveTypes = outputs.Select(o => o.GetType().Name).ToArray();
            plan.CanonicalAfter = canonical;
            plan.GeometryAfter = geometry;
            plan.HistoryProjectionAfter = history;
            plan.CurveInventoryAfter = curves;
            plan.PartHelperTagsAfter = helpers;
            plan.SectionTagsAfter = sectionTags.ToArray();
        }
        return true;
    }

    private static Record BuildUg11SketchProjectionResult(Ug11SketchProjectionPlan plan,
        string revisionId, string mutationState, bool verified, Record evidence)
    {
        Record result = new Record(StringComparer.Ordinal);
        result["kind"] = "edit_sketch_projection";
        result["revision_id"] = revisionId;
        result["mutation_state"] = mutationState;
        result["sketch_id"] = plan.SketchId;
        result["sketch_tag"] = plan.SketchTag;
        string targetFeatureId = plan.FeatureId;
        try
        {
            if (plan.Sketch != null && plan.Sketch.Feature != null && !String.IsNullOrEmpty(plan.Sketch.Feature.JournalIdentifier))
                targetFeatureId = plan.Sketch.Feature.JournalIdentifier;
        }
        catch { }
        result["target_feature_id"] = targetFeatureId;
        result["target_feature_tag"] = plan.FeatureTag;
        result["source_curve_ids"] = Ug11P2ReadSupport.ObjectStrings(plan.Request.SourceCurveIds);
        result["output_curve_ids"] = Ug11P2ReadSupport.ObjectStrings(plan.OutputCurveIds);
        result["output_curve_tags"] = Ug11P2ReadSupport.ObjectStrings(plan.OutputCurveTags);
        result["output_curve_types"] = Ug11P2ReadSupport.ObjectStrings(plan.OutputCurveTypes);
        result["associative"] = plan.Request.Associative;
        result["direction_xyz"] = ProjectionVector(plan.Direction);
        result["native_operation"] = plan.NativeOperationEvidence;
        result["evidence"] = evidence ?? new Record(StringComparer.Ordinal);
        result["verified"] = verified;
        return result;
    }

#endif
}
