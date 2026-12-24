namespace ElectroFlow.Core.Geometry;

public readonly record struct Point2D(double X, double Y)
{
    public static Point2D operator +(Point2D a, Point2D b) => new(a.X + b.X, a.Y + b.Y);
    public static Point2D operator -(Point2D a, Point2D b) => new(a.X - b.X, a.Y - b.Y);

    public double DistanceTo(Point2D other)
    {
        double dx = X - other.X;
        double dy = Y - other.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public double DistanceSquaredTo(Point2D other)
    {
        double dx = X - other.X;
        double dy = Y - other.Y;
        return dx * dx + dy * dy;
    }
}

public static class LogicalGrid
{
    public const double GridSize = 10.0;

    public static double Snap(double value) => Math.Round(value / GridSize, MidpointRounding.AwayFromZero) * GridSize;

    public static Point2D Snap(Point2D point) => new(Snap(point.X), Snap(point.Y));

    public static bool IsGridAligned(double value, double epsilon = 1e-6)
        => Math.Abs(value - Snap(value)) <= epsilon;

    public static bool IsGridAligned(Point2D point, double epsilon = 1e-6)
        => IsGridAligned(point.X, epsilon) && IsGridAligned(point.Y, epsilon);

    public static int NormalizeRotation(int degrees)
    {
        int r = degrees % 360;
        if (r < 0) r += 360;
        return (int)(Math.Round(r / 90.0) * 90) % 360;
    }

    public static Point2D RotateAround(Point2D localPoint, Point2D origin, int rotationDegrees)
    {
        int rot = NormalizeRotation(rotationDegrees);
        double dx = localPoint.X - origin.X;
        double dy = localPoint.Y - origin.Y;

        (double rx, double ry) = rot switch
        {
            90 => (-dy, dx),
            180 => (-dx, -dy),
            270 => (dy, -dx),
            _ => (dx, dy)
        };

        return Snap(new Point2D(origin.X + rx, origin.Y + ry));
    }
}
