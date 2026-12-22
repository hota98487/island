namespace Island.Core.Geometry;

/// <summary>
/// Силуэт острова: скруглённый прямоугольник с «непрерывными» углами, жидкой нижней
/// кромкой и тягой к курсору. Координаты — от центра фигуры, ось Y направлена вниз.
/// Точек достаточно много, чтобы рисовать контур простой ломаной: сплайн на неравных
/// отрезках давал бы петли на стыке прямой кромки и угла.
/// </summary>
public static class IslandOutline
{
    public const int CornerSteps = 12;
    public const int TopSteps = 24;
    public const int SideSteps = 6;
    public const int BottomSteps = 64;

    /// <summary>Сколько точек пишет <see cref="Build"/>.</summary>
    public const int PointCount = 4 * CornerSteps + TopSteps + 2 * SideSteps + BottomSteps;

    /// <summary>Индекс первой точки правой стенки (она же конец правого верхнего угла).</summary>
    public const int RightSideStart = TopSteps + CornerSteps;

    /// <summary>Индекс первой точки правого нижнего угла — отсюда начинается «жидкая» часть контура.</summary>
    public const int BottomRightStart = RightSideStart + SideSteps;

    /// <summary>Индекс первой точки левой стенки (она же конец левого нижнего угла).</summary>
    public const int LeftSideStart = BottomRightStart + CornerSteps + BottomSteps + CornerSteps;

    /// <summary>Индекс первой точки левого верхнего угла.</summary>
    public const int TopLeftStart = LeftSideStart + SideSteps;

    /// <summary>Дальше этого расстояния (логические пиксели) пилюля на курсор не реагирует.</summary>
    public const double Influence = 130;

    /// <summary>Максимальное вытягивание кромки к курсору.</summary>
    public const double MaxPull = 26;

    // Таблица четверти окружности на 12 шагов: все 4 угла симметричны, тригонометрия считается один раз при старте.
    private static readonly double[] CornerSin = BuildTrig(Math.Sin);
    private static readonly double[] CornerCos = BuildTrig(Math.Cos);

    // Потоково-локальный кэш базового контура без волны и тяги: пока размеры и скругление не меняются,
    // верх, боковые стенки и все 4 угла берутся готовыми — пересчитывается только нижняя жидкая кромка.
    [ThreadStatic]
    private static OutlineCache? _cache;

    private static double[] BuildTrig(Func<double, double> fn)
    {
        var table = new double[CornerSteps];
        for (var i = 0; i < CornerSteps; i++)
            table[i] = fn(Math.PI / 2 * i / CornerSteps);
        return table;
    }

    private sealed class OutlineCache
    {
        public double Width;
        public double Height;
        public double Radius;
        public double Smoothing;
        public double Extent;
        public bool Valid;
        public readonly Vec2[] BasePoints = new Vec2[PointCount];
    }

    /// <summary>
    /// Пишет контур по часовой стрелке, начиная с левого конца верхней кромки.
    /// </summary>
    /// <param name="smoothing">0 — обычные дуги (капсула), 1 — мягкие «яблочные» углы панели.</param>
    /// <param name="wave">Смещения нижней кромки по узлам слева направо, плюс — вниз. Может быть пустым.</param>
    /// <param name="pull">0..1 — сила тяги к курсору. Ноль отключает расчёт.</param>
    public static void Build(
        Span<Vec2> points,
        double width,
        double height,
        double radius,
        double smoothing,
        ReadOnlySpan<double> wave,
        double cursorX,
        double cursorY,
        double pull)
    {
        if (points.Length < PointCount)
            throw new ArgumentException("Буфера не хватает на контур.", nameof(points));

        width = Math.Max(8, width);
        height = Math.Max(8, height);
        var halfW = width / 2;
        var halfH = height / 2;
        smoothing = Math.Clamp(smoothing, 0, 1);

        var cache = _cache ??= new OutlineCache();
        double extent;
        if (cache.Valid
            && cache.Width == width
            && cache.Height == height
            && cache.Radius == radius
            && cache.Smoothing == smoothing)
        {
            extent = cache.Extent;
            cache.BasePoints.AsSpan().CopyTo(points);
        }
        else
        {
            // Мягкий угол занимает чуть больше места, чем дуга того же радиуса.
            extent = Math.Min(Math.Clamp(radius, 0, Math.Min(halfW, halfH)) * (1 + 0.26 * smoothing), Math.Min(halfW, halfH));
            var power = 2 / (2 + 0.75 * smoothing);
            Span<double> sinTable = stackalloc double[CornerSteps];
            Span<double> cosTable = stackalloc double[CornerSteps];
            if (power >= 0.999)
            {
                CornerSin.AsSpan().CopyTo(sinTable);
                CornerCos.AsSpan().CopyTo(cosTable);
            }
            else
            {
                for (var i = 0; i < CornerSteps; i++)
                {
                    sinTable[i] = Math.Pow(CornerSin[i], power);
                    cosTable[i] = Math.Pow(CornerCos[i], power);
                }
            }

            var target = cache.BasePoints;
            var index = 0;

            for (var i = 0; i < TopSteps; i++)
                target[index++] = new Vec2(-halfW + extent + (width - 2 * extent) * i / TopSteps, -halfH);

            for (var i = 0; i < CornerSteps; i++)
                target[index++] = new Vec2(halfW - extent + extent * sinTable[i], -halfH + extent - extent * cosTable[i]);

            for (var i = 0; i < SideSteps; i++)
                target[index++] = new Vec2(halfW, -halfH + extent + (height - 2 * extent) * i / SideSteps);

            for (var i = 0; i < CornerSteps; i++)
                target[index++] = new Vec2(halfW - extent + extent * cosTable[i], halfH - extent + extent * sinTable[i]);

            for (var i = 0; i < BottomSteps; i++)
                target[index++] = new Vec2(halfW - extent - (width - 2 * extent) * i / BottomSteps, halfH);

            for (var i = 0; i < CornerSteps; i++)
                target[index++] = new Vec2(-halfW + extent - extent * sinTable[i], halfH - extent + extent * cosTable[i]);

            for (var i = 0; i < SideSteps; i++)
                target[index++] = new Vec2(-halfW, halfH - extent - (height - 2 * extent) * i / SideSteps);

            for (var i = 0; i < CornerSteps; i++)
                target[index++] = new Vec2(-halfW + extent - extent * cosTable[i], -halfH + extent - extent * sinTable[i]);

            cache.Width = width;
            cache.Height = height;
            cache.Radius = radius;
            cache.Smoothing = smoothing;
            cache.Extent = extent;
            cache.Valid = true;
            target.AsSpan().CopyTo(points);
        }

        if (!wave.IsEmpty)
            ApplyWave(points, wave, width, halfW, halfH, extent);

        if (pull > 0.001)
            ApplyPull(points, width, height, halfW, halfH, radius, cursorX, cursorY, pull);
    }

    /// <summary>
    /// Сколько места по каждой оси занимает угол. Ниже линии «низ минус это значение»
    /// кромка может колыхаться, выше — контур неподвижен.
    /// </summary>
    public static double Extent(double width, double height, double radius, double smoothing)
    {
        var half = Math.Min(Math.Max(8, width), Math.Max(8, height)) / 2;
        return Math.Min(Math.Clamp(radius, 0, half) * (1 + 0.26 * Math.Clamp(smoothing, 0, 1)), half);
    }

    public static bool Contains(double x, double y, double width, double height, double radius, double margin = 0)
    {
        return SignedDistance(x, y, width / 2, height / 2, radius) <= margin;
    }

    /// <summary>Расстояние до кромки скруглённого прямоугольника. Отрицательное — точка внутри.</summary>
    public static double SignedDistance(double x, double y, double halfW, double halfH, double radius)
    {
        var r = Math.Clamp(radius, 0, Math.Min(halfW, halfH));
        var dx = Math.Abs(x) - (halfW - r);
        var dy = Math.Abs(y) - (halfH - r);
        var outsideX = Math.Max(dx, 0);
        var outsideY = Math.Max(dy, 0);
        var outside = Math.Sqrt(outsideX * outsideX + outsideY * outsideY);
        var inside = Math.Min(Math.Max(dx, dy), 0);
        return outside + inside - r;
    }

    private static void ApplyWave(Span<Vec2> points, ReadOnlySpan<double> wave, double width, double halfW, double halfH, double extent)
    {
        if (extent <= 0)
            return;

        // У боковых стенок волна гаснет, иначе углы «дышали» бы вместе с ней.
        // Верхние и боковые точки лежат не ниже floor, поэтому обходим только нижнюю дугу.
        var fade = Math.Clamp(1.3 * extent / width, 0.05, 0.5);
        var floor = halfH - extent;
        for (var i = BottomRightStart; i < LeftSideStart; i++)
        {
            var point = points[i];
            if (point.Y <= floor + 0.0001)
                continue;

            var depth = Math.Clamp((point.Y - floor) / extent, 0, 1);
            var u = Math.Clamp((point.X + halfW) / width, 0, 1);
            var window = Smooth(u / fade) * Smooth((1 - u) / fade);
            var offset = Sample(wave, u) * window * depth * depth;
            points[i] = new Vec2(point.X, point.Y + offset);
        }
    }

    private static void ApplyPull(Span<Vec2> points, double width, double height, double halfW, double halfH, double radius, double cursorX, double cursorY, double pull)
    {
        var outside = SignedDistance(cursorX, cursorY, halfW, halfH, radius);
        if (outside <= 0 || outside >= Influence)
            return;

        // Ближе к кромке — сильнее тяга. Смещение размывается по соседним точкам,
        // чтобы кончик не сходился в клюв, а округлялся как капля.
        var proximity = 1 - outside / Influence;
        var maxDisp = MaxPull * pull * (0.35 + 0.65 * proximity) * proximity;
        var sigma = Math.Max(Math.Min(width, height) * 1.6, 46);
        var sigma2 = 2 * sigma * sigma;
        Span<double> offsetX = stackalloc double[PointCount];
        Span<double> offsetY = stackalloc double[PointCount];
        Span<double> blurX = stackalloc double[PointCount];
        Span<double> blurY = stackalloc double[PointCount];

        for (var i = 0; i < PointCount; i++)
        {
            var dx = cursorX - points[i].X;
            var dy = cursorY - points[i].Y;
            var dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist < 0.001)
                continue;

            var falloff = Math.Exp(-(dist * dist) / sigma2);
            var disp = Math.Min(maxDisp * falloff, dist * 0.7);
            offsetX[i] = dx / dist * disp;
            offsetY[i] = dy / dist * disp;
        }

        for (var pass = 0; pass < 3; pass++)
        {
            for (var i = 0; i < PointCount; i++)
            {
                var prev = (i + PointCount - 1) % PointCount;
                var next = (i + 1) % PointCount;
                blurX[i] = offsetX[i] * 0.4 + offsetX[prev] * 0.3 + offsetX[next] * 0.3;
                blurY[i] = offsetY[i] * 0.4 + offsetY[prev] * 0.3 + offsetY[next] * 0.3;
            }

            blurX.CopyTo(offsetX);
            blurY.CopyTo(offsetY);
        }

        for (var i = 0; i < PointCount; i++)
            points[i] = new Vec2(points[i].X + offsetX[i], points[i].Y + offsetY[i]);
    }

    private static double Sample(ReadOnlySpan<double> wave, double u)
    {
        var position = u * (wave.Length - 1);
        var left = (int)Math.Floor(position);
        if (left >= wave.Length - 1)
            return wave[^1];
        var t = position - left;
        return wave[left] * (1 - t) + wave[left + 1] * t;
    }

    private static double Smooth(double value)
    {
        var t = Math.Clamp(value, 0, 1);
        return t * t * (3 - 2 * t);
    }
}
