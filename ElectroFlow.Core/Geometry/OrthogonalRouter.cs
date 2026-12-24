namespace ElectroFlow.Core.Geometry;

public static class OrthogonalRouter
{
    public static List<Point2D> Route(Point2D start, Point2D end, bool horizontalFirst = true)
    {
        var s = LogicalGrid.Snap(start);
        var e = LogicalGrid.Snap(end);

        var raw = new List<Point2D>(4) { s };
        if (Math.Abs(s.X - e.X) > 0.5 && Math.Abs(s.Y - e.Y) > 0.5)
        {
            var elbow = horizontalFirst ? new Point2D(e.X, s.Y) : new Point2D(s.X, e.Y);
            raw.Add(elbow);
        }
        raw.Add(e);
        return SimplifyCollinear(raw);
    }

    public static List<Point2D> SimplifyCollinear(IReadOnlyList<Point2D> points)
    {
        if (points.Count == 0) return [];
        var deduped = new List<Point2D>(points.Count);
        foreach (var rawPt in points)
        {
            var pt = LogicalGrid.Snap(rawPt);
            if (deduped.Count == 0 || deduped[^1].DistanceSquaredTo(pt) > 0.25)
                deduped.Add(pt);
        }

        if (deduped.Count <= 2) return deduped;

        var simplified = new List<Point2D>(deduped.Count) { deduped[0] };
        for (int i = 1; i < deduped.Count - 1; i++)
        {
            var prev = simplified[^1];
            var curr = deduped[i];
            var next = deduped[i + 1];

            bool sameX = Math.Abs(prev.X - curr.X) < 0.5 && Math.Abs(curr.X - next.X) < 0.5;
            bool sameY = Math.Abs(prev.Y - curr.Y) < 0.5 && Math.Abs(curr.Y - next.Y) < 0.5;
            if (!sameX && !sameY)
                simplified.Add(curr);
        }
        simplified.Add(deduped[^1]);
        return simplified;
    }

    public static bool IsPointOnSegment(Point2D p, Point2D a, Point2D b, double tolerance = 1.5)
    {
        bool horizontal = Math.Abs(a.Y - b.Y) <= tolerance;
        bool vertical = Math.Abs(a.X - b.X) <= tolerance;

        if (horizontal)
        {
            double minX = Math.Min(a.X, b.X) - tolerance;
            double maxX = Math.Max(a.X, b.X) + tolerance;
            return Math.Abs(p.Y - a.Y) <= tolerance && p.X >= minX && p.X <= maxX;
        }

        if (vertical)
        {
            double minY = Math.Min(a.Y, b.Y) - tolerance;
            double maxY = Math.Max(a.Y, b.Y) + tolerance;
            return Math.Abs(p.X - a.X) <= tolerance && p.Y >= minY && p.Y <= maxY;
        }

        double segLenSq = a.DistanceSquaredTo(b);
        if (segLenSq < 1e-6) return p.DistanceTo(a) <= tolerance;

        double t = ((p.X - a.X) * (b.X - a.X) + (p.Y - a.Y) * (b.Y - a.Y)) / segLenSq;
        t = Math.Clamp(t, 0.0, 1.0);
        var proj = new Point2D(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y));
        return p.DistanceTo(proj) <= tolerance;
    }

    public static double DistanceToSegment(Point2D p, Point2D a, Point2D b, out Point2D closest)
    {
        double lenSq = a.DistanceSquaredTo(b);
        if (lenSq < 1e-9)
        {
            closest = a;
            return p.DistanceTo(a);
        }
        double t = Math.Clamp(((p.X - a.X) * (b.X - a.X) + (p.Y - a.Y) * (b.Y - a.Y)) / lenSq, 0.0, 1.0);
        closest = new Point2D(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y));
        return p.DistanceTo(closest);
    }
}
