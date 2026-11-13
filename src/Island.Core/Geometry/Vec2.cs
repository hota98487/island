namespace Island.Core.Geometry;

/// <summary>Точка контура в логических пикселях. Ноль — центр пилюли.</summary>
public readonly struct Vec2
{
    public Vec2(double x, double y)
    {
        X = x;
        Y = y;
    }

    public double X { get; }

    public double Y { get; }
}
