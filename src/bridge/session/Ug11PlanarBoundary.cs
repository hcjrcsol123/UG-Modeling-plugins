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
        UFModl model = UFSession.GetUFSession().Modl;
        foreach (Edge edge in face.GetEdges())
        {
            int type, count;
            double[] coordinates;
            model.AskEdgeType(edge.Tag, out type);
            if (type == UFConstants.UF_MODL_LINEAR_EDGE)
            {
                double[] first = new double[3], last = new double[3];
                model.AskEdgeVerts(edge.Tag, first, last, out count);
                if (!Types.Contains("line")) Types.Add("line");
                if (count != 2) { Reason = "linear edge does not have two vertices"; return; }
                coordinates = new double[] { first[0], first[1], first[2], last[0], last[1], last[2] };
            }
            else if (type == UFConstants.UF_MODL_CIRCULAR_EDGE)
            {
                if (!Types.Contains("arc")) Types.Add("arc");
                model.AskCurvePoints(edge.Tag, chordTolerance, 0.01, 0.5, out count, out coordinates);
                if (count < 3 || count > 100000 || coordinates == null || coordinates.Length < count * 3)
                { Reason = "circular edge sampling did not return a supported point count"; return; }
            }
            else
            {
                Types.Add("unsupported");
                Reason = "boundary reconstruction supports line and circular edges";
                return;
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
}
