namespace Island.Core.Motion;

/// <summary>
/// Пружина второго порядка. Лёгкий недобор демпфирования даёт короткий перелёт —
/// из-за него смена размера похожа на каплю, а не на линейный твин.
/// </summary>
public sealed class Spring
{
    public Spring(double initial)
    {
        Value = initial;
        Target = initial;
    }

    public double Value { get; private set; }

    public double Velocity { get; private set; }

    public double Target { get; set; }

    /// <summary>Жёсткость, 1/с². Вместе с <see cref="Damping"/> задаёт характер движения.</summary>
    public double Stiffness { get; set; } = 300;

    /// <summary>Трение, 1/с.</summary>
    public double Damping { get; set; } = 24;

    /// <summary>Обнуляет скорость, чтобы закрытие не продолжило разгон раскрытия.</summary>
    public void KillVelocity() => Velocity = 0;

    public void Step(double dt)
    {
        // Длинный кадр дробится: на шаге больше ~8 мс жёсткая пружина начинает звенеть.
        var steps = Math.Max(1, (int)Math.Ceiling(dt / 0.008));
        var h = dt / steps;
        for (var i = 0; i < steps; i++)
        {
            var acceleration = (Target - Value) * Stiffness - Velocity * Damping;
            Velocity += acceleration * h;
            Value += Velocity * h;
        }
    }

    public bool IsSettled(double epsilon = 0.2)
    {
        return Math.Abs(Target - Value) < epsilon && Math.Abs(Velocity) < epsilon * 8;
    }

    public void Snap()
    {
        Value = Target;
        Velocity = 0;
    }
}
