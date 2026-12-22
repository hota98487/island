namespace Island.Core.Motion;

/// <summary>
/// Нижняя кромка острова как поверхность жидкости: цепочка узлов, связанных натяжением.
/// Кромку раскачивают инерция при смене высоты, всплески (курсор, клик, бит) и лёгкая
/// фоновая волна. В покое узлы возвращаются в ноль, и расчёт можно не вести.
/// </summary>
public sealed class LiquidEdge
{
    public const int Nodes = 48;

    private const double Stiffness = 150;
    private const double Damping = 7.5;
    private const double Tension = 1100;
    private const double MaxOffset = 12;

    private readonly double[] _height = new double[Nodes];
    private readonly double[] _velocity = new double[Nodes];
    private double _time;
    private double _ambient;
    private double _beat;
    private bool _leftBeat;

    /// <summary>Желаемая сила фоновой волны, 0..1. Меняется плавно.</summary>
    public double AmbientTarget { get; set; }

    /// <summary>Громкость музыки 0..1 — волна под неё становится выше.</summary>
    public double Loudness { get; set; }

    /// <summary>Истина, пока кромка заметно движется: рябь либо фоновая волна.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Истина, пока идёт рябь от толчка — ей нужны частые кадры, фоновой волне хватает редких.</summary>
    public bool IsRippling { get; private set; }

    /// <summary>Всплеск в точке <paramref name="position"/> (0 — левый край, 1 — правый).</summary>
    public void Kick(double position, double strength, double spread = 0.14)
    {
        var sigma2 = 2 * spread * spread;
        for (var i = 0; i < Nodes; i++)
        {
            var u = i / (double)(Nodes - 1);
            var d = u - position;
            _velocity[i] += strength * Math.Exp(-(d * d) / sigma2);
        }

        IsActive = true;
    }

    /// <summary>
    /// Удар музыки: кромка на долю секунды выгибается вниз, а фоновая волна становится выше.
    /// Каждый следующий гребень начинается у противоположного края.
    /// </summary>
    public void Beat(double strength)
    {
        strength = Math.Clamp(strength, 0, 1.5);
        _beat = Math.Max(_beat, strength);
        _leftBeat = !_leftBeat;
        Kick(_leftBeat ? 0.32 : 0.68, 126 * strength, 0.13);
        Kick(_leftBeat ? 0.70 : 0.30, -54 * strength, 0.16);
    }

    /// <summary>
    /// Кромка ускоряется вниз с <paramref name="acceleration"/> (пикс/с²) — жидкость отстаёт,
    /// а при торможении перелетает. Отсюда «капля» в конце раскрытия.
    /// </summary>
    public void Inertia(double acceleration, double dt)
    {
        if (Math.Abs(acceleration) < 40)
            return;

        var push = -Math.Clamp(acceleration, -90_000, 90_000) * 0.011 * dt;
        for (var i = 0; i < Nodes; i++)
        {
            var u = i / (double)(Nodes - 1);
            _velocity[i] += push * Math.Sin(Math.PI * u);
        }

        IsActive = true;
    }

    public void Step(double dt)
    {
        _time += dt;
        _ambient += (AmbientTarget - _ambient) * Math.Min(1, dt * 4);
        _beat *= Math.Exp(-dt * 7);
        if (_beat < 0.01)
            _beat = 0;

        if (!IsActive && _ambient < 0.001 && AmbientTarget == 0)
            return;

        // Явная схема устойчива только на коротком шаге, поэтому кадр дробится.
        var steps = Math.Max(1, (int)Math.Ceiling(dt / 0.004));
        var h = dt / steps;
        var energy = 0d;
        for (var step = 0; step < steps; step++)
        {
            for (var i = 0; i < Nodes; i++)
            {
                var left = i == 0 ? 0 : _height[i - 1];
                var right = i == Nodes - 1 ? 0 : _height[i + 1];
                var force = -Stiffness * _height[i] - Damping * _velocity[i] + Tension * (left + right - 2 * _height[i]);
                _velocity[i] += force * h;
            }

            for (var i = 0; i < Nodes; i++)
            {
                _height[i] = Math.Clamp(_height[i] + _velocity[i] * h, -MaxOffset, MaxOffset);
                energy = Math.Max(energy, Math.Abs(_height[i]) + Math.Abs(_velocity[i]) * 0.02);
            }
        }

        IsRippling = energy > 0.05;
        IsActive = IsRippling || _ambient > 0.01 || AmbientTarget > 0.01 || _beat > 0;
        if (!IsRippling && energy > 0)
            Reset();
    }

    /// <summary>Пишет текущие смещения узлов (плюс — вниз) вместе с фоновой волной.</summary>
    public void Fill(Span<double> destination)
    {
        var amplitude = _ambient * (1.1 + 2.2 * Math.Clamp(Loudness, 0, 1)) * (1 + 1.5 * _beat);
        var bulge = _beat * 4.2;
        for (var i = 0; i < Nodes && i < destination.Length; i++)
        {
            var u = i / (double)(Nodes - 1);
            var ambient = amplitude <= 0.001
                ? 0
                : amplitude * (0.62 * Math.Sin(Math.Tau * (1.15 * u - 0.19 * _time))
                               + 0.38 * Math.Sin(Math.Tau * (2.3 * u + 0.27 * _time) + 1.7));
            destination[i] = _height[i] + ambient + bulge * Math.Sin(Math.PI * u);
        }
    }

    private void Reset()
    {
        Array.Clear(_height);
        Array.Clear(_velocity);
    }
}
