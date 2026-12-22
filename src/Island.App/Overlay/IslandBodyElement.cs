using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Island.App.Overlay;

/// <summary>
/// Тело острова одной фигурой: заливка, верхний блик, матовое стекло и сплошной ободок рисуются
/// за один проход <see cref="OnRender"/>. Раньше тело состояло из двух <c>Path</c>: на их стыке
/// градиент ободка давал видимый скачок, а при прозрачной заливке по шву шла тонкая трещина.
/// Смена контура вызывает только <see cref="UIElement.InvalidateVisual"/> — без прохода компоновки.
/// </summary>
internal sealed class IslandBodyElement : FrameworkElement
{
    private static readonly Pen DarkRim = CreateRim(dark: true);
    private static readonly Pen LightRim = CreateRim(dark: false);
    private static readonly Brush DarkSheen = CreateSheen(0x16);
    private static readonly Brush LightSheen = CreateSheen(0x48);
    private static readonly Lazy<Brush> FrostNoise = new(CreateNoise);

    /// <summary>Высота верхнего блика, px.</summary>
    private const double SheenHeight = 28;

    private Geometry? _geometry;
    private Brush? _fill;
    private bool _light;
    private bool _glass;

    /// <summary>Заливка тела. Меняется на месте — отрисовка подхватывает новый цвет сама.</summary>
    public Brush? Fill
    {
        get => _fill;
        set
        {
            _fill = value;
            InvalidateVisual();
        }
    }

    /// <summary>Светлая тема: ободок и блик подбираются под светлую заливку.</summary>
    public bool Light
    {
        get => _light;
        set
        {
            if (_light == value)
                return;

            _light = value;
            InvalidateVisual();
        }
    }

    /// <summary>Режим стекла: поверх заливки ложится лёгкая шумовая текстура матового стекла.</summary>
    public bool Glass
    {
        get => _glass;
        set
        {
            if (_glass == value)
                return;

            _glass = value;
            InvalidateVisual();
        }
    }

    /// <summary>Контур острова целиком (замороженная геометрия в координатах окна).</summary>
    public Geometry? Shape
    {
        get => _geometry;
        set
        {
            _geometry = value;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_geometry is null || _geometry.IsEmpty())
            return;

        // 1. Заливка корпуса.
        dc.DrawGeometry(_fill, null, _geometry);

        var bounds = _geometry.Bounds;
        dc.PushClip(_geometry);
        try
        {
            // 2. Матовое стекло: еле заметная зернистость поверх полупрозрачной заливки.
            if (_glass)
                dc.DrawRectangle(FrostNoise.Value, null, bounds);

            // 3. Верхний specular-блик: подчёркивает объём, не меняя цвет заливки.
            var sheen = new Rect(bounds.X, bounds.Y, bounds.Width, Math.Min(SheenHeight, bounds.Height));
            dc.DrawRectangle(_light ? LightSheen : DarkSheen, null, sheen);
        }
        finally
        {
            dc.Pop();
        }

        // 4. Единый непрерывный ободок: градиент считается по габаритам всей фигуры, шва нет.
        dc.DrawGeometry(null, _light ? LightRim : DarkRim, _geometry);
    }

    private static Pen CreateRim(bool dark)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        if (dark)
        {
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF), 0.0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF), 0.35));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF), 0.78));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF), 1.0));
        }
        else
        {
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x22, 0, 0, 0), 0.0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x12, 0, 0, 0), 0.35));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x10, 0, 0, 0), 0.78));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x1C, 0, 0, 0), 1.0));
        }

        brush.Freeze();
        var pen = new Pen(brush, 1) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        return pen;
    }

    private static Brush CreateSheen(byte alpha)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0xFF, 0xFF, 0xFF), 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>Тайл 64×64 со случайной светотенью; прозрачность кисти 2,5 %.</summary>
    private static Brush CreateNoise()
    {
        const int size = 64;
        var pixels = new byte[size * size * 4];
        var random = new Random(7);
        for (var i = 0; i < size * size; i++)
        {
            var light = random.Next(2) == 0;
            var value = (byte)(light ? 255 : 0);
            var alpha = (byte)random.Next(40, 255);
            // Pbgra32: цвет уже умножен на альфу.
            var premultiplied = (byte)(value * alpha / 255);
            pixels[i * 4] = premultiplied;
            pixels[i * 4 + 1] = premultiplied;
            pixels[i * 4 + 2] = premultiplied;
            pixels[i * 4 + 3] = alpha;
        }

        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Pbgra32, null, pixels, size * 4);
        bitmap.Freeze();
        var brush = new ImageBrush(bitmap)
        {
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, size, size),
            Stretch = Stretch.None,
            Opacity = 0.025
        };
        brush.Freeze();
        return brush;
    }
}
