using System.Windows;
using System.Windows.Media;

namespace Island.App.Controls;

/// <summary>
/// Персонаж острова. Следит глазами за курсором, моргает и качается под громкость музыки.
/// Рисуется в условной сетке 28×28 и масштабируется под свой размер.
/// </summary>
public sealed class CharacterView : FrameworkElement
{
    public static readonly (string Id, string Name)[] Characters =
    [
        ("eyes", "Глазки"),
        ("drop", "Капля"),
        ("moth", "Мотылёк"),
        ("cube", "Кубик"),
        ("cat", "Кот"),
        ("ghost", "Призрак"),
        ("robot", "Робот"),
        ("none", "Без персонажа")
    ];

    private static readonly Random Random = new();
    private static readonly Brush White = Brushes.White;
    private static readonly Brush Ink = Brushes.Black;

    private string _id = "eyes";
    private Vector _look;
    private Vector _lookTarget;
    private double _level;
    private double _blink;          // 0 — глаза открыты, 1 — закрыты
    private double _blinkTimer = 2;
    private double _blinkPhase = -1; // −1 — не моргаем, иначе прогресс 0..1
    private double _time;

    public CharacterView()
    {
        Width = 28;
        Height = 28;
        IsHitTestVisible = false;
    }

    public string CharacterId
    {
        get => _id;
        set
        {
            _id = Characters.Any(item => item.Id == value) ? value : "eyes";
            Visibility = _id == "none" ? Visibility.Collapsed : Visibility.Visible;
            InvalidateVisual();
        }
    }

    /// <summary>Истина, пока идёт движение и нужны частые кадры: моргание, поворот глаз, музыка.</summary>
    public bool NeedsFrames { get; private set; }

    /// <param name="cursor">Курсор в координатах этого элемента, либо null, если следить не за чем.</param>
    /// <param name="level">Громкость музыки 0..1.</param>
    public void Tick(Point? cursor, double level, double dt)
    {
        if (_id == "none" || !IsVisible)
        {
            NeedsFrames = false;
            return;
        }

        _time += dt;
        if (cursor is { } point)
        {
            var direction = point - new Point(ActualWidth / 2, ActualHeight / 2);
            var distance = direction.Length;
            _lookTarget = distance < 1 ? new Vector(0, 0) : direction / distance * Math.Min(1, distance / 160);
        }
        else
        {
            _lookTarget = new Vector(0, 0);
        }

        var before = _look;
        _look += (_lookTarget - _look) * Math.Min(1, dt * 12);
        _level += (Math.Clamp(level, 0, 1) - _level) * Math.Min(1, dt * (level > _level ? 22 : 7));

        var wasBlinking = _blinkPhase >= 0;
        _blinkTimer -= dt;
        if (_blinkTimer <= 0 && _blinkPhase < 0)
        {
            _blinkPhase = 0;
            _blinkTimer = 2.4 + Random.NextDouble() * 4;
        }

        if (_blinkPhase >= 0)
        {
            _blinkPhase += dt / 0.16;
            _blink = Math.Sin(Math.Min(1, _blinkPhase) * Math.PI);
            if (_blinkPhase >= 1)
            {
                _blinkPhase = -1;
                _blink = 0;
            }
        }

        var moving = (_look - before).Length > 0.002 || (_lookTarget - _look).Length > 0.01;
        var floating = _id is "ghost" or "moth";
        NeedsFrames = moving || _blinkPhase >= 0 || _level > 0.015 || floating;

        // Перерисовка только когда что-то изменилось: в покое персонаж не тратит ни кадра.
        if (NeedsFrames || wasBlinking)
            InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        if (_id == "none" || ActualWidth <= 0)
            return;

        var scale = Math.Min(ActualWidth, ActualHeight) / 28.0;
        context.PushTransform(new TranslateTransform(ActualWidth / 2, ActualHeight / 2));
        context.PushTransform(new ScaleTransform(scale, scale));

        // Под музыку персонаж подпрыгивает и слегка сплющивается.
        var bounce = -_level * 2.2;
        var squashY = 1 - _level * 0.10;
        var squashX = 1 + _level * 0.07;
        context.PushTransform(new TranslateTransform(0, bounce));
        context.PushTransform(new ScaleTransform(squashX, squashY, 0, 12));

        switch (_id)
        {
            case "drop":
                DrawDrop(context);
                break;
            case "moth":
                DrawMoth(context);
                break;
            case "cube":
                DrawCube(context);
                break;
            case "cat":
                DrawCat(context);
                break;
            case "ghost":
                DrawGhost(context);
                break;
            case "robot":
                DrawRobot(context);
                break;
            default:
                DrawEyes(context);
                break;
        }

        context.Pop();
        context.Pop();
        context.Pop();
        context.Pop();
    }

    /// <summary>Главный персонаж: два белых глаза-капсулы с подвижными зрачками.</summary>
    private void DrawEyes(DrawingContext context)
    {
        var open = 1 - 0.9 * _blink;
        var wide = 1 + _level * 0.12;
        foreach (var side in new[] { -1, 1 })
        {
            var center = new Point(side * 6.6, 0);
            var halfW = 4.7 * wide;
            var halfH = 6.6 * wide * open;
            // На светлой пилюле белый глаз обводится тонкой линией, иначе он сливается с фоном.
            var rim = Ui.IsLight ? new Pen(Ui.EyeRim, 0.9) : null;
            context.DrawRoundedRectangle(White, rim, new Rect(center.X - halfW, center.Y - halfH, halfW * 2, halfH * 2), Math.Min(halfW, halfH), Math.Min(halfW, halfH));
            if (open < 0.35)
                continue;

            var pupil = new Point(center.X + _look.X * 2.1, center.Y + _look.Y * 3.0);
            var radius = 2.5 + _level * 0.5;
            context.DrawEllipse(Ink, null, pupil, radius, Math.Min(radius, halfH));
            context.DrawEllipse(White, null, new Point(pupil.X - 0.8, pupil.Y - 0.9), 0.75, 0.75);
        }
    }

    private void DrawDrop(DrawingContext context)
    {
        var body = new StreamGeometry();
        using (var path = body.Open())
        {
            path.BeginFigure(new Point(0, -12), true, true);
            path.BezierTo(new Point(3.5, -7.5), new Point(11, -1.5), new Point(11, 4), true, true);
            path.BezierTo(new Point(11, 10), new Point(6, 13), new Point(0, 13), true, true);
            path.BezierTo(new Point(-6, 13), new Point(-11, 10), new Point(-11, 4), true, true);
            path.BezierTo(new Point(-11, -1.5), new Point(-3.5, -7.5), new Point(0, -12), true, true);
        }

        body.Freeze();
        context.DrawGeometry(new SolidColorBrush(Color.FromRgb(0x64, 0xD2, 0xFF)), null, body);
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(0x70, 255, 255, 255)), null, new Point(-4.5, -1.5), 2.2, 3.4);
        DotEyes(context, 3.6, 4.5, 1.7, 1.6, 1.4);
    }

    private void DrawMoth(DrawingContext context)
    {
        // Крылья машут под музыку, в тишине лишь слегка подрагивают.
        var flap = 0.78 + 0.22 * Math.Sin(_time * (6 + _level * 16)) * (0.25 + _level);
        var wing = new SolidColorBrush(Color.FromArgb(0xC8, 255, 255, 255));
        foreach (var side in new[] { -1, 1 })
        {
            context.PushTransform(new ScaleTransform(flap, 1, side * 4, 0));
            context.DrawEllipse(wing, null, new Point(side * 9.5, -3.5), 6.2, 5.2);
            context.DrawEllipse(wing, null, new Point(side * 8.2, 5.2), 4.6, 3.8);
            context.Pop();
        }

        context.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xD6, 0xC4, 0xA0)), null, new Point(0, 1), 5.6, 10.5);
        var feeler = new Pen(new SolidColorBrush(Color.FromRgb(0xD6, 0xC4, 0xA0)), 1.1) { EndLineCap = PenLineCap.Round };
        context.DrawLine(feeler, new Point(-1.6, -8.5), new Point(-4.4, -13));
        context.DrawLine(feeler, new Point(1.6, -8.5), new Point(4.4, -13));
        DotEyes(context, 2.4, -3.2, 1.4, 0.9, 1.0);
    }

    private void DrawCube(DrawingContext context)
    {
        context.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x78, 0xA8, 0xD2)), null, new Rect(-11.5, -10.5, 23, 22), 6, 6);
        context.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0x38, 255, 255, 255)), null, new Rect(-9, -8.4, 18, 4.5), 2.5, 2.5);

        var open = 1 - 0.9 * _blink;
        foreach (var side in new[] { -1, 1 })
        {
            var center = new Point(side * 4.6, 1.2);
            context.DrawEllipse(White, null, center, 3.6, Math.Max(0.4, 3.6 * open));
            if (open > 0.4)
                context.DrawEllipse(Ink, null, new Point(center.X + _look.X * 1.5, center.Y + _look.Y * 1.5), 1.7, 1.7);
        }
    }

    private void DrawCat(DrawingContext context)
    {
        var fur = new SolidColorBrush(Color.FromRgb(0xF4, 0xA2, 0x59));
        var twitch = _level * 1.6;
        foreach (var side in new[] { -1, 1 })
        {
            var ear = new StreamGeometry();
            using (var path = ear.Open())
            {
                path.BeginFigure(new Point(side * 10.5, -3), true, true);
                path.LineTo(new Point(side * (9.5 + twitch * 0.3), -13 - twitch), true, true);
                path.LineTo(new Point(side * 2.5, -8.5), true, true);
            }

            ear.Freeze();
            context.DrawGeometry(fur, null, ear);
        }

        context.DrawEllipse(fur, null, new Point(0, 2), 12, 10.5);
        DotEyes(context, 4.8, 1, 1.9 - _level * 0.3, 2.0, 1.6);
        context.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x8A, 0x3B, 0x2A)), null, new Point(0, 5.2), 1.3, 0.9);
    }

    private void DrawGhost(DrawingContext context)
    {
        // Призрак парит сам по себе, а подол колышется.
        var lift = Math.Sin(_time * 2.2) * 1.2;
        context.PushTransform(new TranslateTransform(0, lift));
        var body = new StreamGeometry();
        using (var path = body.Open())
        {
            path.BeginFigure(new Point(-10, 11), true, true);
            path.LineTo(new Point(-10, -2), true, true);
            path.ArcTo(new Point(10, -2), new Size(10, 10), 0, false, SweepDirection.Clockwise, true, true);
            path.LineTo(new Point(10, 11), true, true);
            for (var i = 0; i < 4; i++)
            {
                var x = 10 - (i + 1) * 5.0;
                var dip = 2.2 + Math.Sin(_time * 5 + i * 1.4) * 0.9;
                path.QuadraticBezierTo(new Point(x + 2.5, 11 - dip * 2), new Point(x, 11), true, true);
            }
        }

        body.Freeze();
        context.DrawGeometry(new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xF5)), null, body);
        DotEyes(context, 3.9, -1.5, 1.9, 2.5, 1.5);
        context.Pop();
    }

    private void DrawRobot(DrawingContext context)
    {
        var metal = new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93));
        var glow = new SolidColorBrush(Ui.Mix(Color.FromRgb(0x55, 0x55, 0x5A), Ui.AccentColor, 0.35 + _level * 0.65));
        context.DrawRectangle(metal, null, new Rect(-0.8, -13, 1.6, 4));
        context.DrawEllipse(glow, null, new Point(0, -13), 2 + _level, 2 + _level);
        context.DrawRoundedRectangle(metal, null, new Rect(-11.5, -9.5, 23, 20), 5.5, 5.5);
        context.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1E)), null, new Rect(-8.5, -5.5, 17, 9.5), 3, 3);

        var open = 1 - 0.9 * _blink;
        foreach (var side in new[] { -1, 1 })
        {
            var center = new Point(side * 4 + _look.X * 1.2, -0.8 + _look.Y * 1.0);
            context.DrawRoundedRectangle(Ui.Accent, null, new Rect(center.X - 1.9, center.Y - 2.2 * open, 3.8, 4.4 * open), 1, 1);
        }

        context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x5A, 0x5A, 0x60)), null, new Rect(-4.5, 6.2, 9, 1.4));
    }

    /// <summary>Пара чёрных глаз-точек для персонажей с телом.</summary>
    private void DotEyes(DrawingContext context, double apart, double y, double radius, double travelX, double travelY)
    {
        var open = 1 - 0.92 * _blink;
        foreach (var side in new[] { -1, 1 })
        {
            var center = new Point(side * apart + _look.X * travelX, y + _look.Y * travelY);
            context.DrawEllipse(Ink, null, center, radius, Math.Max(0.25, radius * open));
            if (open > 0.5)
                context.DrawEllipse(White, null, new Point(center.X - radius * 0.3, center.Y - radius * 0.35), radius * 0.3, radius * 0.3);
        }
    }
}

/// <summary>Четыре полоски эквалайзера в пилюле. Высота следует за реальной громкостью.</summary>
public sealed class EqualizerBars : FrameworkElement
{
    private const int Count = 4;
    private readonly double[] _heights = new double[Count];
    private readonly double[] _phases = [0.3, 1.9, 0.9, 2.6];
    private readonly double[] _speeds = [7.1, 5.3, 8.4, 6.2];

    public EqualizerBars()
    {
        Width = 18;
        Height = 14;
        IsHitTestVisible = false;
    }

    public Brush Fill { get; set; } = Brushes.White;

    public bool IsMoving { get; private set; }

    public void Tick(double level, bool playing, double dt)
    {
        // Если уровень звука получить не удалось, полоски всё равно живут, пока трек играет.
        var drive = playing ? Math.Max(Math.Clamp(level * 1.9, 0, 1), 0.28) : 0;
        var changed = false;
        for (var i = 0; i < Count; i++)
        {
            _phases[i] += dt * _speeds[i];
            var target = playing ? 0.18 + 0.82 * drive * (0.5 + 0.5 * Math.Sin(_phases[i])) : 0.14;
            var next = _heights[i] + (target - _heights[i]) * Math.Min(1, dt * 16);
            changed |= Math.Abs(next - _heights[i]) > 0.004;
            _heights[i] = next;
        }

        IsMoving = playing || changed;
        if (changed)
            InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        const double barWidth = 3;
        var gap = (ActualWidth - barWidth * Count) / (Count - 1);
        for (var i = 0; i < Count; i++)
        {
            var height = Math.Max(barWidth, ActualHeight * _heights[i]);
            var x = i * (barWidth + gap);
            context.DrawRoundedRectangle(Fill, null, new Rect(x, (ActualHeight - height) / 2, barWidth, height), 1.5, 1.5);
        }
    }
}

/// <summary>Значок погоды, нарисованный вручную: в системном шрифте подходящих нет.</summary>
public sealed class WeatherIcon : FrameworkElement
{
    private static readonly Brush Sun = new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x0A));
    private static Brush MoonFill => Ui.MoonFill;
    private static Brush Cloud => Ui.Cloud;
    private static Brush DarkCloud => Ui.DarkCloud;
    private static readonly Brush Water = new SolidColorBrush(Color.FromRgb(0x64, 0xD2, 0xFF));

    private string _kind = "cloudy";
    private bool _isDay = true;

    public WeatherIcon(double size = 18)
    {
        Width = size;
        Height = size;
        IsHitTestVisible = false;
    }

    /// <summary>clear, partly, cloudy, fog, drizzle, rain, snow или storm.</summary>
    public void Set(string kind, bool isDay)
    {
        if (_kind == kind && _isDay == isDay)
            return;
        _kind = kind;
        _isDay = isDay;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        var scale = Math.Min(ActualWidth, ActualHeight) / 24.0;
        context.PushTransform(new ScaleTransform(scale, scale));
        switch (_kind)
        {
            case "clear":
                DrawSky(context, new Point(12, 12), 1);
                break;
            case "partly":
                DrawSky(context, new Point(8.5, 8.5), 0.72);
                DrawCloud(context, Cloud, 2.5, 3.5, 0.92);
                break;
            case "fog":
                var pen = new Pen(Cloud, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                context.DrawLine(pen, new Point(4, 8), new Point(20, 8));
                context.DrawLine(pen, new Point(6, 12.5), new Point(18, 12.5));
                context.DrawLine(pen, new Point(4, 17), new Point(20, 17));
                break;
            case "drizzle":
            case "rain":
                DrawCloud(context, DarkCloud, 1, -1.5, 1);
                var drop = new Pen(Water, 1.8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                var count = _kind == "rain" ? 3 : 2;
                for (var i = 0; i < count; i++)
                {
                    var x = (_kind == "rain" ? 8 : 10) + i * 4.2;
                    context.DrawLine(drop, new Point(x, 17.5), new Point(x - 1.4, 21.5));
                }

                break;
            case "snow":
                DrawCloud(context, Cloud, 1, -1.5, 1);
                for (var i = 0; i < 3; i++)
                    context.DrawEllipse(Brushes.White, null, new Point(8 + i * 4.2, 19.6 + (i % 2) * 1.6), 1.25, 1.25);
                break;
            case "storm":
                DrawCloud(context, DarkCloud, 1, -1.5, 1);
                var bolt = new StreamGeometry();
                using (var path = bolt.Open())
                {
                    path.BeginFigure(new Point(13.2, 14.8), true, true);
                    path.LineTo(new Point(9.4, 19.8), true, false);
                    path.LineTo(new Point(12, 19.8), true, false);
                    path.LineTo(new Point(10.6, 23.6), true, false);
                    path.LineTo(new Point(15, 18.2), true, false);
                    path.LineTo(new Point(12.4, 18.2), true, false);
                }

                bolt.Freeze();
                context.DrawGeometry(Sun, null, bolt);
                break;
            default:
                DrawCloud(context, Cloud, 1, 1.5, 1.06);
                break;
        }

        context.Pop();
    }

    /// <summary>Солнце днём, полумесяц ночью.</summary>
    private void DrawSky(DrawingContext context, Point center, double size)
    {
        if (_isDay)
        {
            context.DrawEllipse(Sun, null, center, 4.6 * size, 4.6 * size);
            var ray = new Pen(Sun, 1.8 * size) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            for (var i = 0; i < 8; i++)
            {
                var angle = Math.PI / 4 * i;
                var direction = new Vector(Math.Cos(angle), Math.Sin(angle));
                context.DrawLine(ray, center + direction * 7.2 * size, center + direction * 9.4 * size);
            }

            return;
        }

        var disc = new EllipseGeometry(center, 7 * size, 7 * size);
        var bite = new EllipseGeometry(new Point(center.X + 3.6 * size, center.Y - 2.6 * size), 6 * size, 6 * size);
        var moon = new CombinedGeometry(GeometryCombineMode.Exclude, disc, bite);
        moon.Freeze();
        context.DrawGeometry(MoonFill, null, moon);
    }

    private static void DrawCloud(DrawingContext context, Brush brush, double dx, double dy, double size)
    {
        context.PushTransform(new TranslateTransform(dx, dy));
        context.PushTransform(new ScaleTransform(size, size, 12, 14));
        context.DrawEllipse(brush, null, new Point(8.2, 14.2), 4.4, 4.4);
        context.DrawEllipse(brush, null, new Point(13.2, 11.4), 5.6, 5.6);
        context.DrawEllipse(brush, null, new Point(17.4, 14.6), 3.9, 3.9);
        context.DrawRoundedRectangle(brush, null, new Rect(5.2, 12.6, 15.4, 6), 3, 3);
        context.Pop();
        context.Pop();
    }
}

/// <summary>QR-код из матрицы модулей: чёрные квадраты на белой подложке.</summary>
public sealed class QrView : FrameworkElement
{
    private bool[,]? _modules;

    public void Set(bool[,]? modules)
    {
        _modules = modules;
        InvalidateVisual();
    }

    public bool HasCode => _modules is not null;

    protected override void OnRender(DrawingContext context)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        context.DrawRoundedRectangle(Brushes.White, null, new Rect(0, 0, size, size), 10, 10);
        if (_modules is null)
            return;

        var count = _modules.GetLength(0);
        var inner = size - 12;
        var cell = inner / count;
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            for (var y = 0; y < count; y++)
            {
                for (var x = 0; x < count; x++)
                {
                    if (!_modules[y, x])
                        continue;

                    // Небольшой нахлёст убирает волосяные щели между соседними модулями.
                    var left = 6 + x * cell;
                    var top = 6 + y * cell;
                    path.BeginFigure(new Point(left, top), true, true);
                    path.LineTo(new Point(left + cell + 0.06, top), false, false);
                    path.LineTo(new Point(left + cell + 0.06, top + cell + 0.06), false, false);
                    path.LineTo(new Point(left, top + cell + 0.06), false, false);
                }
            }
        }

        geometry.Freeze();
        context.DrawGeometry(Brushes.Black, null, geometry);
    }
}
