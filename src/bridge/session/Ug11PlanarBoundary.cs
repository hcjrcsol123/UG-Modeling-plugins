using System;
using System.Collections.Generic;
using NXOpen;
using NXOpen.UF;

// Reconstructs the observed boundary in the plane using NX edge endpoints and
// the same circular-edge sampling tolerance as the full bridge.
internal sealed class Ug11PlanarBoundary
{
    private const double JoinToleranceMm = 1e-6;
    internal readonly List<string> Types = new List<string>();
    internal double[] Centroid;
    internal string Reason;
    internal int? LoopCount;

    private struct Point
    {
        internal double X, Y;
        internal Point(double x, double y) { X = x; Y = y; }
    }

    internal Ug11PlanarBoundary(Face face, double[] origin, double[] x, double[] y, double chordTolerance)
    {
        List<List<Point>> paths = new List<List<Point>>();
        UFSession uf = UFSession.GetUFSession();
        UFModl model = uf.Modl;
        foreach (Edge edge in face.GetEdges())
        {
            if (edge == null || edge.Tag == Tag.Null) continue;
            int type = -1;
            int count = 0;
            double[] coordinates = null;
            try
            {
                model.AskEdgeType(edge.Tag, out type);
            }
            catch
            {
                type = -1;
            }
            if (type == UFConstants.UF_MODL_LINEAR_EDGE)
            {
                if (!Types.Contains("line")) Types.Add("line");
                double[] first = new double[3], last = new double[3];
                bool gotVerts = false;
                try
                {
                    model.AskEdgeVerts(edge.Tag, first, last, out count);
                    gotVerts = (count == 2);
                }
                catch
                {
                    gotVerts = false;
                }
                if (gotVerts)
                {
                    coordinates = new double[] { first[0], first[1], first[2], last[0], last[1], last[2] };
                }
                else
                {
                    string evalReason;
                    if (!TrySampleEdgeWithEvaluator(uf, edge.Tag, chordTolerance, out count, out coordinates, out evalReason))
                    {
                        Reason = String.IsNullOrEmpty(evalReason) ? "linear edge does not have two vertices" : evalReason;
                        return;
                    }
                }
            }
            else if (type == UFConstants.UF_MODL_CIRCULAR_EDGE)
            {
                if (!Types.Contains("arc")) Types.Add("arc");
                bool sampled = false;
                try
                {
                    model.AskCurvePoints(edge.Tag, chordTolerance, 0.01, 0.5, out count, out coordinates);
                    sampled = (count >= 3 && count <= 100000 && coordinates != null && coordinates.Length >= count * 3);
                }
                catch
                {
                    sampled = false;
                }
                if (!sampled)
                {
                    string evalReason;
                    if (!TrySampleEdgeWithEvaluator(uf, edge.Tag, chordTolerance, out count, out coordinates, out evalReason))
                    {
                        Reason = String.IsNullOrEmpty(evalReason) ? "circular edge sampling did not return a supported point count" : evalReason;
                        return;
                    }
                }
            }
            else
            {
                string edgeLabel = ClassifyEdgeLabel(edge);
                if (!Types.Contains(edgeLabel)) Types.Add(edgeLabel);
                string evalReason;
                if (!TrySampleEdgeWithEvaluator(uf, edge.Tag, chordTolerance, out count, out coordinates, out evalReason))
                {
                    bool fallbackSampled = false;
                    try
                    {
                        model.AskCurvePoints(edge.Tag, chordTolerance, 0.01, 0.5, out count, out coordinates);
                        fallbackSampled = (count >= 2 && count <= 100000 && coordinates != null && coordinates.Length >= count * 3);
                    }
                    catch
                    {
                        fallbackSampled = false;
                    }
                    if (!fallbackSampled)
                    {
                        Reason = String.IsNullOrEmpty(evalReason) ? "edge sampling failed for curved boundary edge" : evalReason;
                        return;
                    }
                }
            }
            List<Point> path = new List<Point>();
            for (int i = 0; i < count * 3; i += 3)
            {
                double[] point = { coordinates[i] - origin[0], coordinates[i + 1] - origin[1], coordinates[i + 2] - origin[2] };
                Point projected = new Point(Ug11PlanarFace.Dot(point, x), Ug11PlanarFace.Dot(point, y));
                if (path.Count == 0 || !Near(projected, path[path.Count - 1])) path.Add(projected);
            }
            if (path.Count < 2) { Reason = "edge endpoints are degenerate"; return; }
            paths.Add(path);
        }

        List<List<Point>> loops = JoinLoops(paths);
        if (loops == null || loops.Count == 0) { Reason = "edges do not form unambiguous closed loops"; return; }
        LoopCount = loops.Count;
        double areaSum = 0, weightedX = 0, weightedY = 0;
        foreach (List<Point> loop in loops)
        {
            double crossSum = 0, momentX = 0, momentY = 0;
            for (int i = 1; i < loop.Count; i++)
            {
                Point a = loop[i - 1], b = loop[i];
                double cross = a.X * b.Y - b.X * a.Y;
                crossSum += cross;
                momentX += (a.X + b.X) * cross;
                momentY += (a.Y + b.Y) * cross;
            }
            if (Math.Abs(crossSum) <= 1e-10) { Reason = "a boundary loop has degenerate area"; return; }
            double nestingSign = 1;
            foreach (List<Point> other in loops)
                if (other != loop && Inside(other, loop[0])) nestingSign *= -1;
            double weight = nestingSign * Math.Sign(crossSum);
            areaSum += weight * crossSum;
            weightedX += weight * momentX;
            weightedY += weight * momentY;
        }
        if (!(areaSum > 1e-10)) { Reason = "boundary has no positive enclosed area"; return; }
        double cx = weightedX / (3 * areaSum), cy = weightedY / (3 * areaSum);
        Centroid = new double[3];
        for (int i = 0; i < 3; i++) Centroid[i] = origin[i] + x[i] * cx + y[i] * cy;
    }

    private static List<List<Point>> JoinLoops(List<List<Point>> paths)
    {
        List<List<Point>> loops = new List<List<Point>>();
        while (paths.Count > 0)
        {
            List<Point> loop = paths[paths.Count - 1];
            paths.RemoveAt(paths.Count - 1);
            while (!Near(loop[0], loop[loop.Count - 1]))
            {
                Point end = loop[loop.Count - 1];
                int match = -1;
                bool reverse = false;
                for (int i = 0; i < paths.Count; i++)
                {
                    List<Point> path = paths[i];
                    bool joinsFirst = Near(end, path[0]), joinsLast = Near(end, path[path.Count - 1]);
                    if (!joinsFirst && !joinsLast) continue;
                    if (match >= 0 || (joinsFirst && joinsLast)) return null;
                    match = i;
                    reverse = joinsLast;
                }
                if (match < 0) return null;
                List<Point> next = paths[match];
                paths.RemoveAt(match);
                if (reverse) next.Reverse();
                loop.AddRange(next.GetRange(1, next.Count - 1));
            }
            if (loop.Count < 4) return null;
            loop[loop.Count - 1] = loop[0];
            loops.Add(loop);
        }
        return loops;
    }

    private static bool Near(Point a, Point b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return dx * dx + dy * dy <= JoinToleranceMm * JoinToleranceMm;
    }

    private static bool Inside(List<Point> loop, Point point)
    {
        bool inside = false;
        for (int i = 1; i < loop.Count; i++)
        {
            Point a = loop[i - 1], b = loop[i];
            if ((a.Y > point.Y) != (b.Y > point.Y) &&
                point.X < (b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }

    private static string ClassifyEdgeLabel(Edge edge)
    {
        try
        {
            Edge.EdgeType edgeType = edge.SolidEdgeType;
            if (edgeType == Edge.EdgeType.Linear) return "line";
            if (edgeType == Edge.EdgeType.Circular) return "arc";
            if (edgeType == Edge.EdgeType.Elliptical) return "ellipse";
            return edgeType.ToString().ToLowerInvariant();
        }
        catch
        {
            return "curve";
        }
    }

    private static bool TrySampleEdgeWithEvaluator(UFSession uf, Tag edgeTag, double chordTolerance,
        out int count, out double[] coordinates, out string reason)
    {
        count = 0;
        coordinates = null;
        reason = null;
        const int InitialSegments = 16;
        const int MaxDepth = 8;
        const int MaxPoints = 4096;
        double effectiveTol = Math.Max(chordTolerance, 1e-4);
        double effectiveTolSq = effectiveTol * effectiveTol;
        IntPtr evaluator = IntPtr.Zero;
        try
        {
            uf.Eval.Initialize2(edgeTag, out evaluator);
            if (evaluator == IntPtr.Zero)
            {
                reason = "edge evaluator is unavailable";
                return false;
            }
            double[] limits = new double[2];
            uf.Eval.AskLimits(evaluator, limits);
            if (Double.IsNaN(limits[0]) || Double.IsInfinity(limits[0]) ||
                Double.IsNaN(limits[1]) || Double.IsInfinity(limits[1]) ||
                Math.Abs(limits[1] - limits[0]) <= 1e-12)
            {
                reason = "edge evaluator parameter limits are degenerate";
                return false;
            }
            double tStart = limits[0];
            double tEnd = limits[1];
            if (tEnd < tStart)
            {
                double swap = tStart;
                tStart = tEnd;
                tEnd = swap;
            }

            List<double[]> sampled = new List<double[]>(InitialSegments + 1);
            double[] prevPt = new double[3];
            uf.Eval.Evaluate(evaluator, 0, tStart, prevPt, new double[0]);
            if (!IsFinite3(prevPt))
            {
                reason = "edge evaluator returned non-finite coordinates";
                return false;
            }
            sampled.Add(prevPt);
            double prevT = tStart;
            for (int i = 1; i <= InitialSegments; i++)
            {
                double curT = tStart + (tEnd - tStart) * i / InitialSegments;
                double[] curPt = new double[3];
                uf.Eval.Evaluate(evaluator, 0, curT, curPt, new double[0]);
                if (!IsFinite3(curPt))
                {
                    reason = "edge evaluator returned non-finite coordinates";
                    return false;
                }
                SubdivideEdgeSample(uf, evaluator, prevT, prevPt, curT, curPt, effectiveTolSq, 0, MaxDepth, MaxPoints, sampled);
                sampled.Add(curPt);
                prevT = curT;
                prevPt = curPt;
            }

            if (sampled.Count < 2)
            {
                reason = "edge evaluator did not produce enough points";
                return false;
            }
            count = sampled.Count;
            coordinates = new double[count * 3];
            for (int i = 0; i < count; i++)
            {
                double[] pt = sampled[i];
                coordinates[i * 3] = pt[0];
                coordinates[i * 3 + 1] = pt[1];
                coordinates[i * 3 + 2] = pt[2];
            }
            return true;
        }
        catch (Exception ex)
        {
            reason = "edge evaluator sampling failed: " + ex.GetType().Name;
            return false;
        }
        finally
        {
            if (evaluator != IntPtr.Zero)
            {
                try { uf.Eval.Free(evaluator); }
                catch { }
            }
        }
    }

    private static void SubdivideEdgeSample(UFSession uf, IntPtr evaluator,
        double ta, double[] pa, double tb, double[] pb,
        double tolSq, int depth, int maxDepth, int maxPoints, List<double[]> sampled)
    {
        if (depth >= maxDepth || sampled.Count >= maxPoints) return;
        double tm = 0.5 * (ta + tb);
        double[] pm = new double[3];
        uf.Eval.Evaluate(evaluator, 0, tm, pm, new double[0]);
        if (!IsFinite3(pm)) return;
        if (PointToSegmentDistanceSq(pm, pa, pb) <= tolSq) return;
        SubdivideEdgeSample(uf, evaluator, ta, pa, tm, pm, tolSq, depth + 1, maxDepth, maxPoints, sampled);
        if (sampled.Count < maxPoints) sampled.Add(pm);
        SubdivideEdgeSample(uf, evaluator, tm, pm, tb, pb, tolSq, depth + 1, maxDepth, maxPoints, sampled);
    }

    private static double PointToSegmentDistanceSq(double[] p, double[] a, double[] b)
    {
        double abx = b[0] - a[0], aby = b[1] - a[1], abz = b[2] - a[2];
        double apx = p[0] - a[0], apy = p[1] - a[1], apz = p[2] - a[2];
        double abLenSq = abx * abx + aby * aby + abz * abz;
        double t = abLenSq <= 1e-18 ? 0.0 : (apx * abx + apy * aby + apz * abz) / abLenSq;
        if (t < 0.0) t = 0.0;
        else if (t > 1.0) t = 1.0;
        double dx = p[0] - (a[0] + t * abx);
        double dy = p[1] - (a[1] + t * aby);
        double dz = p[2] - (a[2] + t * abz);
        return dx * dx + dy * dy + dz * dz;
    }

    private static bool IsFinite3(double[] p)
    {
        return p != null && p.Length >= 3 &&
            !Double.IsNaN(p[0]) && !Double.IsInfinity(p[0]) &&
            !Double.IsNaN(p[1]) && !Double.IsInfinity(p[1]) &&
            !Double.IsNaN(p[2]) && !Double.IsInfinity(p[2]);
    }
}
