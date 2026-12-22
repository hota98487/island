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
    private static readonly int[] Sides = [-1, 1];
    private static readonly Brush White = Brushes.White;
    private static readonly Brush Ink = Brushes.Black;

    // Предзамороженные кисти, перья и геометрии — ноль аллокаций на кадр в OnRender.
    private static readonly Pen LightEyeRimPen = FrozenPen(Color.FromArgb(0x40, 0x00, 0x00, 0x00), 0.9);
    private static readonly Pen LightRimPen = FrozenPen(Color.FromArgb(0x3C, 0x1C, 0x1C, 0x24), 0.85);

    private static readonly StreamGeometry DropBody = CreateDropBody();
    private static readonly Brush DropFill = VerticalGradient(Color.FromRgb(0x8A, 0xE4, 0xFF), Color.FromRgb(0x30, 0xA8, 0xF0));
    private static readonly Brush DropHighlight = FrozenBrush(0x78, 0xFF, 0xFF, 0xFF);

    private static readonly Brush MothWingDark = VerticalGradient(Color.FromArgb(0xDC, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xA8, 0xD8, 0xE8, 0xFF));
    private static readonly Brush MothWingLight = VerticalGradient(Color.FromArgb(0xF0, 0xF4, 0xF5, 0xFA), Color.FromArgb(0xD8, 0xDC, 0xE2, 0xEE));
    private static readonly Brush MothBodyFill = VerticalGradient(Color.FromRgb(0xE4, 0xD4, 0xB2), Color.FromRgb(0xB6, 0x9D, 0x74));
    private static readonly Pen MothFeelerPen = FrozenPen(Color.FromRgb(0xB6, 0x9D, 0x74), 1.1, roundCap: true);

    private static readonly Brush CubeFill = VerticalGradient(Color.FromRgb(0x90, 0xBE, 0xE8), Color.FromRgb(0x5A, 0x8C, 0xB8));
    private static readonly Brush CubeShine = FrozenBrush(0x42, 0xFF, 0xFF, 0xFF);

    private static readonly Brush CatFur = VerticalGradient(Color.FromRgb(0xFC, 0xB8, 0x72), Color.FromRgb(0xDE, 0x82, 0x38));
    private static readonly Brush CatInnerEar = FrozenBrush(0xFF, 0xF4, 0xA6, 0xB6);
    private static readonly Brush CatNose = FrozenBrush(0xFF, 0x8A, 0x3B, 0x2A);
    private static readonly Pen CatWhiskerPen = FrozenPen(Color.FromArgb(0x90, 0x5C, 0x2E, 0x18), 0.75, roundCap: true);
    private static readonly StreamGeometry CatLeftEar = CreateCatEar(-1, inner: false);
    private static readonly StreamGeometry CatRightEar = CreateCatEar(1, inner: false);
    private static readonly StreamGeometry CatLeftInnerEar = CreateCatEar(-1, inner: true);
    private static readonly StreamGeometry CatRightInnerEar = CreateCatEar(1, inner: true);

    private static readonly Brush GhostFillDark = VerticalGradient(Color.FromRgb(0xFA, 0xFA, 0xFF), Color.FromRgb(0xDC, 0xDC, 0xEA));
    private static readonly Brush GhostFillLight = VerticalGradient(Color.FromRgb(0xFF, 0xFF, 0xFF), Color.FromRgb(0xE2, 0xE4, 0xF0));
    private static readonly StreamGeometry[] GhostFrames = CreateGhostFrames(24);

    private static readonly Brush RobotMetal = VerticalGradient(Color.FromRgb(0xA8, 0xA8, 0xB0), Color.FromRgb(0x72, 0x72, 0x7A));
    private static readonly Brush RobotVisor = FrozenBrush(0xFF, 0x1C, 0x1C, 0x1E);
    private static readonly Brush RobotMouth = FrozenBrush(0xFF, 0x5A, 0x5A, 0x60);
    private static readonly Color RobotTipBase = Color.FromRgb(0x55, 0x55, 0x5A);

    // Переиспользуемые трансформы и кисть кончика антенны — без выделений памяти в OnRender.
    private readonly MatrixTransform _rootTransform = new();
    private readonly ScaleTransform _mothLeftWing = new(1, 1, -4, 0);
    private readonly ScaleTransform _mothRightWing = new(1, 1, 4, 0);
    private readonly RotateTransform _catLeftEarXform = new(0, -7, -6);
    private readonly RotateTransform _catRightEarXform = new(0, 7, -6);
    private readonly TranslateTransform _ghostLift = new();
    private readonly SolidColorBrush _robotTipBrush = new(RobotTipBase);
    private Color _robotGlowAccent;
    private RadialGradientBrush? _robotAntennaGlow;
    private RadialGradientBrush? _robotEyeGlow;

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
        Loaded += (_, _) =>
        {
            Ui.ThemeChanged -= OnThemeChanged;
            Ui.ThemeChanged += OnThemeChanged;
        };
        Unloaded += (_, _) => Ui.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged() => InvalidateVisual();

    /// <summary>Энергосбережение: не держит постоянную покадровую анимацию для призрака и мотылька.</summary>
    public bool PowerSaving { get; set; }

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
        var floating = !PowerSaving && _id is "ghost" or "moth";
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

        // Под музыку персонаж подпрыгивает и слегка сплющивается.
        var bounce = -_level * 2.2;
        var squashY = 1 - _level * 0.10;
        var squashX = 1 + _level * 0.07;

        var matrix = Matrix.Identity;
        matrix.ScaleAt(squashX, squashY, 0, 12);
        matrix.Translate(0, bounce);
        matrix.Scale(scale, scale);
        matrix.Translate(ActualWidth / 2, ActualHeight / 2);
        _rootTransform.Matrix = matrix;
        context.PushTransform(_rootTransform);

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
    }

    /// <summary>Главный персонаж: два белых глаза-капсулы с подвижными зрачками.</summary>
    private void DrawEyes(DrawingContext context)
    {
        var open = 1 - 0.9 * _blink;
        var wide = 1 + _level * 0.12;
        var rim = Ui.IsLight ? LightEyeRimPen : null;
        foreach (var side in Sides)
        {
            var center = new Point(side * 6.6, 0);
            var halfW = 4.7 * wide;
            var halfH = 6.6 * wide * open;
            // На светлой пилюле белый глаз обводится тонкой линией, иначе он сливается с фоном.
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
        context.DrawGeometry(DropFill, null, DropBody);
        context.DrawEllipse(DropHighlight, null, new Point(-4.5, -1.5), 2.2, 3.4);
        DotEyes(context, 3.6, 4.5, 1.7, 1.6, 1.4);
    }

    private void DrawMoth(DrawingContext context)
    {
        // Крылья машут под музыку, в тишине лишь слегка подрагивают.
        var flap = 0.78 + 0.22 * Math.Sin(_time * (6 + _level * 16)) * (0.25 + _level);
        var wing = Ui.IsLight ? MothWingLight : MothWingDark;
        var rim = Ui.IsLight ? LightRimPen : null;
        foreach (var side in Sides)
        {
            var wingTransform = side < 0 ? _mothLeftWing : _mothRightWing;
            wingTransform.ScaleX = flap;
            context.PushTransform(wingTransform);
            context.DrawEllipse(wing, rim, new Point(side * 9.5, -3.5), 6.2, 5.2);
            context.DrawEllipse(wing, rim, new Point(side * 8.2, 5.2), 4.6, 3.8);
            context.Pop();
        }

        context.DrawEllipse(MothBodyFill, null, new Point(0, 1), 5.6, 10.5);
        context.DrawLine(MothFeelerPen, new Point(-1.6, -8.5), new Point(-4.4, -13));
        context.DrawLine(MothFeelerPen, new Point(1.6, -8.5), new Point(4.4, -13));
        DotEyes(context, 2.4, -3.2, 1.4, 0.9, 1.0);
    }

    private void DrawCube(DrawingContext context)
    {
        context.DrawRoundedRectangle(CubeFill, null, new Rect(-11.5, -10.5, 23, 22), 6, 6);
        context.DrawRoundedRectangle(CubeShine, null, new Rect(-9, -8.4, 18, 4.5), 2.5, 2.5);

        var open = 1 - 0.9 * _blink;
        foreach (var side in Sides)
        {
            var center = new Point(side * 4.6, 1.2);
            context.DrawEllipse(White, null, center, 3.6, Math.Max(0.4, 3.6 * open));
            if (open > 0.4)
                context.DrawEllipse(Ink, null, new Point(center.X + _look.X * 1.5, center.Y + _look.Y * 1.5), 1.7, 1.7);
        }
    }

    private void DrawCat(DrawingContext context)
    {
        var angle = _level * 8.0;
        _catLeftEarXform.Angle = -angle;
        context.PushTransform(_catLeftEarXform);
        context.DrawGeometry(CatFur, null, CatLeftEar);
        context.DrawGeometry(CatInnerEar, null, CatLeftInnerEar);
        context.Pop();

        _catRightEarXform.Angle = angle;
        context.PushTransform(_catRightEarXform);
        context.DrawGeometry(CatFur, null, CatRightEar);
        context.DrawGeometry(CatInnerEar, null, CatRightInnerEar);
        context.Pop();

        context.DrawEllipse(CatFur, null, new Point(0, 2), 12, 10.5);
        DotEyes(context, 4.8, 1, 1.9 - _level * 0.3, 2.0, 1.6);
        context.DrawEllipse(CatNose, null, new Point(0, 5.2), 1.3, 0.9);

        foreach (var side in Sides)
        {
            context.DrawLine(CatWhiskerPen, new Point(side * 7.2, 3.8), new Point(side * 12.8, 2.8));
            context.DrawLine(CatWhiskerPen, new Point(side * 7.2, 5.4), new Point(side * 12.4, 6.2));
        }
    }

    private void DrawGhost(DrawingContext context)
    {
        // Призрак парит сам по себе, а подол колышется по предзамороженным кадрам.
        _ghostLift.Y = Math.Sin(_time * 2.2) * 1.2;
        context.PushTransform(_ghostLift);
        var phase = (_time * 5.0) % Math.Tau;
        if (phase < 0)
            phase += Math.Tau;
        var index = (int)(phase / Math.Tau * GhostFrames.Length) % GhostFrames.Length;
        var fill = Ui.IsLight ? GhostFillLight : GhostFillDark;
        var rim = Ui.IsLight ? LightRimPen : null;
        context.DrawGeometry(fill, rim, GhostFrames[index]);
        DotEyes(context, 3.9, -1.5, 1.9, 2.5, 1.5);
        context.Pop();
    }

    private void DrawRobot(DrawingContext context)
    {
        var accent = Ui.AccentColor;
        if (_robotAntennaGlow is null || _robotEyeGlow is null || _robotGlowAccent != accent)
        {
            _robotGlowAccent = accent;
            _robotAntennaGlow = RadialGlow(accent, 0x72);
            _robotEyeGlow = RadialGlow(accent, 0x54);
        }

        _robotTipBrush.Color = Ui.Mix(RobotTipBase, accent, 0.35 + _level * 0.65);
        context.DrawRectangle(RobotMetal, null, new Rect(-0.8, -13, 1.6, 4));
        var aura = 4.2 + _level * 1.8;
        context.DrawEllipse(_robotAntennaGlow, null, new Point(0, -13), aura, aura);
        context.DrawEllipse(_robotTipBrush, null, new Point(0, -13), 2 + _level, 2 + _level);
        context.DrawRoundedRectangle(RobotMetal, null, new Rect(-11.5, -9.5, 23, 20), 5.5, 5.5);
        context.DrawRoundedRectangle(RobotVisor, null, new Rect(-8.5, -5.5, 17, 9.5), 3, 3);

        var open = 1 - 0.9 * _blink;
        foreach (var side in Sides)
        {
            var center = new Point(side * 4 + _look.X * 1.2, -0.8 + _look.Y * 1.0);
            context.DrawEllipse(_robotEyeGlow, null, center, 3.6, Math.Max(0.8, 3.8 * open));
            context.DrawRoundedRectangle(Ui.Accent, null, new Rect(center.X - 1.9, center.Y - 2.2 * open, 3.8, 4.4 * open), 1, 1);
        }

        context.DrawRectangle(RobotMouth, null, new Rect(-4.5, 6.2, 9, 1.4));
    }

    /// <summary>Пара чёрных глаз-точек для персонажей с телом.</summary>
    private void DotEyes(DrawingContext context, double apart, double y, double radius, double travelX, double travelY)
    {
        var open = 1 - 0.92 * _blink;
        foreach (var side in Sides)
        {
            var center = new Point(side * apart + _look.X * travelX, y + _look.Y * travelY);
            context.DrawEllipse(Ink, null, center, radius, Math.Max(0.25, radius * open));
            if (open > 0.5)
                context.DrawEllipse(White, null, new Point(center.X - radius * 0.3, center.Y - radius * 0.35), radius * 0.3, radius * 0.3);
        }
    }

    private static SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush VerticalGradient(Color top, Color bottom)
    {
        var brush = new LinearGradientBrush(top, bottom, new Point(0.5, 0), new Point(0.5, 1));
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush RadialGlow(Color color, byte centerAlpha)
    {
        var brush = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(centerAlpha, color.R, color.G, color.B), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1));
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color, double thickness, bool roundCap = false)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness);
        if (roundCap)
        {
            pen.StartLineCap = PenLineCap.Round;
            pen.EndLineCap = PenLineCap.Round;
        }
        pen.Freeze();
        return pen;
    }

    private static StreamGeometry CreateDropBody()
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
        return body;
    }

    private static StreamGeometry CreateCatEar(int side, bool inner)
    {
        var ear = new StreamGeometry();
        using (var path = ear.Open())
        {
            if (!inner)
            {
                path.BeginFigure(new Point(side * 10.5, -3), true, true);
                path.LineTo(new Point(side * 9.5, -13), true, true);
                path.LineTo(new Point(side * 2.5, -8.5), true, true);
            }
            else
            {
                path.BeginFigure(new Point(side * 9.1, -4.6), true, true);
                path.LineTo(new Point(side * 8.6, -10.8), true, true);
                path.LineTo(new Point(side * 4.4, -7.8), true, true);
            }
        }
        ear.Freeze();
        return ear;
    }

    private static StreamGeometry[] CreateGhostFrames(int count)
    {
        var frames = new StreamGeometry[count];
        for (var f = 0; f < count; f++)
        {
            var phase = Math.Tau * f / count;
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
                    var dip = 2.2 + Math.Sin(phase + i * 1.4) * 0.9;
                    path.QuadraticBezierTo(new Point(x + 2.5, 11 - dip * 2), new Point(x, 11), true, true);
                }
            }
            body.Freeze();
            frames[f] = body;
        }
        return frames;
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

    private Brush _fill = Brushes.White;

    public Brush Fill
    {
        get => _fill;
        set
        {
            if (ReferenceEquals(_fill, value))
                return;
            _fill = value;
            InvalidateVisual();
        }
    }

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
    private static readonly Brush Sun = FrozenBrush(Color.FromRgb(0xFF, 0xD6, 0x0A));
    private static readonly Brush SnowLight = FrozenBrush(Color.FromRgb(0x5B, 0x82, 0xA8));
    private static readonly Pen WaterPen = FrozenPen(Color.FromRgb(0x64, 0xD2, 0xFF), 1.8);
    private static readonly Pen FogDarkPen = FrozenPen(Color.FromRgb(0xD1, 0xD1, 0xD6), 2.0);
    private static readonly Pen FogLightPen = FrozenPen(Color.FromRgb(0xA4, 0xA4, 0xAE), 2.0);
    private static readonly Pen SunRayFull = FrozenPen(Color.FromRgb(0xFF, 0xD6, 0x0A), 1.8);
    private static readonly Pen SunRaySmall = FrozenPen(Color.FromRgb(0xFF, 0xD6, 0x0A), 1.8 * 0.72);
    private static readonly StreamGeometry StormBolt = CreateStormBolt();
    private static readonly Geometry MoonFull = CreateMoon(new Point(12, 12), 1);
    private static readonly Geometry MoonPartly = CreateMoon(new Point(8.5, 8.5), 0.72);
    private static readonly Vector[] SunRays = CreateSunRays();

    private static Brush MoonFill => Ui.MoonFill;
    private static Brush Cloud => Ui.Cloud;
    private static Brush DarkCloud => Ui.DarkCloud;

    private readonly ScaleTransform _scaleTransform = new();
    private readonly MatrixTransform _cloudTransform = new();
    private string _kind = "cloudy";
    private bool _isDay = true;

    public WeatherIcon(double size = 18)
    {
        Width = size;
        Height = size;
        IsHitTestVisible = false;
        Loaded += (_, _) =>
        {
            Ui.ThemeChanged -= OnThemeChanged;
            Ui.ThemeChanged += OnThemeChanged;
        };
        Unloaded += (_, _) => Ui.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged() => InvalidateVisual();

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
        _scaleTransform.ScaleX = scale;
        _scaleTransform.ScaleY = scale;
        context.PushTransform(_scaleTransform);
        switch (_kind)
        {
            case "clear":
                DrawSky(context, new Point(12, 12), 1, full: true);
                break;
            case "partly":
                DrawSky(context, new Point(8.5, 8.5), 0.72, full: false);
                DrawCloud(context, Cloud, 2.5, 3.5, 0.92);
                break;
            case "fog":
                var pen = Ui.IsLight ? FogLightPen : FogDarkPen;
                context.DrawLine(pen, new Point(4, 8), new Point(20, 8));
                context.DrawLine(pen, new Point(6, 12.5), new Point(18, 12.5));
                context.DrawLine(pen, new Point(4, 17), new Point(20, 17));
                break;
            case "drizzle":
            case "rain":
                DrawCloud(context, DarkCloud, 1, -1.5, 1);
                var count = _kind == "rain" ? 3 : 2;
                for (var i = 0; i < count; i++)
                {
                    var x = (_kind == "rain" ? 8 : 10) + i * 4.2;
                    context.DrawLine(WaterPen, new Point(x, 17.5), new Point(x - 1.4, 21.5));
                }

                break;
            case "snow":
                DrawCloud(context, Cloud, 1, -1.5, 1);
                var snow = Ui.IsLight ? SnowLight : Brushes.White;
                for (var i = 0; i < 3; i++)
                    context.DrawEllipse(snow, null, new Point(8 + i * 4.2, 19.6 + (i % 2) * 1.6), 1.25, 1.25);
                break;
            case "storm":
                DrawCloud(context, DarkCloud, 1, -1.5, 1);
                context.DrawGeometry(Sun, null, StormBolt);
                break;
            default:
                DrawCloud(context, Cloud, 1, 1.5, 1.06);
                break;
        }

        context.Pop();
    }

    /// <summary>Солнце днём, полумесяц ночью.</summary>
    private void DrawSky(DrawingContext context, Point center, double size, bool full)
    {
        if (_isDay)
        {
            context.DrawEllipse(Sun, null, center, 4.6 * size, 4.6 * size);
            var ray = full ? SunRayFull : SunRaySmall;
            for (var i = 0; i < SunRays.Length; i++)
                context.DrawLine(ray, center + SunRays[i] * 7.2 * size, center + SunRays[i] * 9.4 * size);
            return;
        }

        context.DrawGeometry(MoonFill, null, full ? MoonFull : MoonPartly);
    }

    private void DrawCloud(DrawingContext context, Brush brush, double dx, double dy, double size)
    {
        var matrix = Matrix.Identity;
        matrix.ScaleAt(size, size, 12, 14);
        matrix.Translate(dx, dy);
        _cloudTransform.Matrix = matrix;
        context.PushTransform(_cloudTransform);
        context.DrawEllipse(brush, null, new Point(8.2, 14.2), 4.4, 4.4);
        context.DrawEllipse(brush, null, new Point(13.2, 11.4), 5.6, 5.6);
        context.DrawEllipse(brush, null, new Point(17.4, 14.6), 3.9, 3.9);
        context.DrawRoundedRectangle(brush, null, new Rect(5.2, 12.6, 15.4, 6), 3, 3);
        context.Pop();
    }

    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color, double thickness)
    {
        var pen = new Pen(FrozenBrush(color), thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }

    private static StreamGeometry CreateStormBolt()
    {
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
        return bolt;
    }

    private static Geometry CreateMoon(Point center, double size)
    {
        var disc = new EllipseGeometry(center, 7 * size, 7 * size);
        var bite = new EllipseGeometry(new Point(center.X + 3.6 * size, center.Y - 2.6 * size), 6 * size, 6 * size);
        var moon = new CombinedGeometry(GeometryCombineMode.Exclude, disc, bite);
        moon.Freeze();
        return moon;
    }

    private static Vector[] CreateSunRays()
    {
        var rays = new Vector[8];
        for (var i = 0; i < 8; i++)
        {
            var angle = Math.PI / 4 * i;
            rays[i] = new Vector(Math.Cos(angle), Math.Sin(angle));
        }
        return rays;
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
