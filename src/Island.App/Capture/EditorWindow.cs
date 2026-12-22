using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Island.App.Controls;
using Island.App.Host;
using Island.Platform.Capture;
using Microsoft.Win32;
using ShapePath = System.Windows.Shapes.Path;

namespace Island.App.Capture;

/// <summary>
/// Редактор снимка: перо, стрелка, рамка, текст, маркер и размытие. Готовый снимок
/// копируется в буфер (Enter или Ctrl+C) либо сохраняется (Ctrl+S).
/// </summary>
internal sealed class EditorWindow : Window
{
    private static readonly Color[] Palette =
    [
        Color.FromRgb(0xFF, 0x45, 0x3A),
        Color.FromRgb(0xFF, 0x9F, 0x0A),
        Color.FromRgb(0xFF, 0xD6, 0x0A),
        Color.FromRgb(0x30, 0xD1, 0x58),
        Color.FromRgb(0x0A, 0x84, 0xFF),
        Colors.White,
        Colors.Black
    ];

    private readonly IslandServices _services;
    private readonly BitmapSource _image;
    private readonly string _path;
    private readonly Grid _sheet = new();
    private readonly Canvas _canvas = new() { Background = Brushes.Transparent, ClipToBounds = true };
    private readonly Stack<UIElement> _undo = new();
    private readonly Dictionary<string, Button> _toolButtons = [];
    private readonly List<Border> _swatches = [];
    private readonly double _thickness;

    private string _tool = "arrow";
    private Color _color = Palette[0];
    private Point _start;
    private Shape? _draft;
    private Polyline? _stroke;
    private TextBox? _editing;

    public EditorWindow(IslandServices services, BitmapSource image, string path)
    {
        _services = services;
        _image = image;
        _path = path;

        Title = "Снимок — Island";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = Ui.TextFont;
        Topmost = true;
        if (App.Offscreen)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -20000;
            Top = 0;
            ShowActivated = false;
            ShowInTaskbar = false;
        }

        // Снимок показывается точка в точку, пока помещается на экране; иначе уменьшается.
        var monitor = ScreenCapture.MonitorAtCursor();
        var scale = monitor.Scale;
        _thickness = Math.Max(2, 3 * scale);
        var maxWidth = monitor.Width / scale * 0.86;
        var maxHeight = monitor.Height / scale * 0.76;
        var naturalWidth = image.PixelWidth / scale;
        var naturalHeight = image.PixelHeight / scale;
        var fit = Math.Min(1, Math.Min(maxWidth / naturalWidth, maxHeight / naturalHeight));

        _sheet.Width = image.PixelWidth;
        _sheet.Height = image.PixelHeight;
        _sheet.Children.Add(new Image { Source = image, Stretch = Stretch.Fill });
        _sheet.Children.Add(_canvas);
        var view = new Viewbox
        {
            Child = _sheet,
            Width = Math.Max(360, naturalWidth * fit),
            Height = naturalHeight * fit,
            Stretch = Stretch.Uniform
        };

        var body = Ui.Rows("*", "auto");
        var frame = new Border { Child = view, CornerRadius = new CornerRadius(10), ClipToBounds = true, Margin = new Thickness(10, 10, 10, 0) };
        body.Children.Add(frame.At(0, 0));
        body.Children.Add(BuildToolbar().At(1, 0));

        Content = new Border
        {
            Child = body,
            Background = Ui.WindowBack,
            BorderBrush = Ui.SurfaceStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Margin = new Thickness(18),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 28, ShadowDepth = 8, Direction = 270, Opacity = 0.5 }
        };

        _canvas.MouseLeftButtonDown += OnDown;
        _canvas.MouseMove += OnMove;
        _canvas.MouseLeftButtonUp += OnUp;
        SelectTool(_tool);
        SelectColor(_color);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (_editing is not null)
        {
            if (e.Key == Key.Escape)
            {
                CommitText();
                e.Handled = true;
            }

            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                Close();
                break;
            case Key.Z when control:
                Undo();
                break;
            case Key.C when control:
            case Key.Enter:
                CopyAndClose();
                break;
            case Key.S when control:
                Save(_path);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    // ── Панель инструментов ──────────────────────────────────────────────────

    private UIElement BuildToolbar()
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(10, 8, 10, 10) };
        void Tool(string id, string glyph, string tip)
        {
            var button = Ui.IconButton(glyph, () => SelectTool(id), tip, 34, 15);
            _toolButtons[id] = button;
            bar.Children.Add(button);
        }

        Tool("arrow", Icons.Arrow, "Стрелка");
        Tool("rect", Icons.Rectangle, "Рамка");
        Tool("pen", Icons.Pen, "Перо");
        Tool("marker", Icons.Highlight, "Маркер");
        Tool("text", Icons.Text, "Текст");
        Tool("blur", Icons.Blur, "Размытие");
        bar.Children.Add(Divider());

        foreach (var color in Palette)
        {
            var swatch = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(color),
                BorderThickness = new Thickness(2),
                BorderBrush = Brushes.Transparent,
                Margin = new Thickness(3, 0, 3, 0),
                Cursor = Cursors.Hand,
                Tag = color,
                VerticalAlignment = VerticalAlignment.Center
            };
            swatch.MouseLeftButtonDown += (_, args) =>
            {
                SelectColor(color);
                args.Handled = true;
            };
            _swatches.Add(swatch);
            bar.Children.Add(swatch);
        }

        bar.Children.Add(Divider());
        bar.Children.Add(Ui.IconButton(Icons.Undo, Undo, "Отменить · Ctrl+Z", 34, 15));
        bar.Children.Add(Ui.IconButton(Icons.TextScan, () => _ = ReadTextAsync(), "Распознать текст и скопировать", 34, 15));
        bar.Children.Add(Ui.IconButton(Icons.Save, SaveAs, "Сохранить как… · Ctrl+S сохраняет на месте", 34, 15));
        bar.Children.Add(Divider());
        var copy = Ui.ChipButton(Icons.Copy, "Копировать", CopyAndClose, "Enter");
        copy.Tag = "on";
        copy.Margin = new Thickness(2, 0, 6, 0);
        bar.Children.Add(copy);
        bar.Children.Add(Ui.IconButton(Icons.Close, Close, "Закрыть · Esc", 34, 13));

        // За свободное место панели окно можно таскать.
        var host = new Border { Child = bar, Background = Brushes.Transparent };
        host.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ButtonState == MouseButtonState.Pressed)
                DragMove();
        };
        return host;
    }

    private static Border Divider() => new() { Width = 1, Height = 20, Background = Ui.Stroke, Margin = new Thickness(8, 0, 8, 0) };

    private void SelectTool(string id)
    {
        CommitText();
        _tool = id;
        foreach (var (key, button) in _toolButtons)
            button.Background = key == id ? Ui.Accent : Brushes.Transparent;
        _canvas.Cursor = id == "text" ? Cursors.IBeam : Cursors.Cross;
    }

    private void SelectColor(Color color)
    {
        _color = color;
        foreach (var swatch in _swatches)
            swatch.BorderBrush = (Color)swatch.Tag == color ? Ui.Text : Brushes.Transparent;
        if (_editing is not null)
            _editing.Foreground = new SolidColorBrush(color);
    }

    // ── Рисование ────────────────────────────────────────────────────────────

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        CommitText();
        _start = e.GetPosition(_canvas);
        var brush = new SolidColorBrush(_color);
        switch (_tool)
        {
            case "text":
                StartText(_start);
                e.Handled = true;
                return;
            case "pen":
            case "marker":
                _stroke = new Polyline
                {
                    Stroke = _tool == "marker" ? new SolidColorBrush(Color.FromArgb(0x70, _color.R, _color.G, _color.B)) : brush,
                    StrokeThickness = _tool == "marker" ? _thickness * 5 : _thickness,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = _tool == "marker" ? PenLineCap.Square : PenLineCap.Round,
                    StrokeEndLineCap = _tool == "marker" ? PenLineCap.Square : PenLineCap.Round
                };
                _stroke.Points.Add(_start);
                Add(_stroke);
                break;
            case "arrow":
                _draft = new ShapePath { Stroke = brush, Fill = brush, StrokeThickness = _thickness, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round };
                Add(_draft);
                break;
            default:
                _draft = new Rectangle
                {
                    Stroke = _tool == "blur" ? Brushes.White : brush,
                    StrokeThickness = _tool == "blur" ? 1 : _thickness,
                    StrokeDashArray = _tool == "blur" ? [4, 3] : null,
                    RadiusX = _tool == "blur" ? 0 : _thickness,
                    RadiusY = _tool == "blur" ? 0 : _thickness
                };
                Canvas.SetLeft(_draft, _start.X);
                Canvas.SetTop(_draft, _start.Y);
                Add(_draft);
                break;
        }

        _canvas.CaptureMouse();
        e.Handled = true;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;

        var point = e.GetPosition(_canvas);
        if (_stroke is not null)
        {
            _stroke.Points.Add(point);
            return;
        }

        switch (_draft)
        {
            case ShapePath arrow:
                arrow.Data = ArrowGeometry(_start, point);
                break;
            case Rectangle rectangle:
                Canvas.SetLeft(rectangle, Math.Min(_start.X, point.X));
                Canvas.SetTop(rectangle, Math.Min(_start.Y, point.Y));
                rectangle.Width = Math.Abs(point.X - _start.X);
                rectangle.Height = Math.Abs(point.Y - _start.Y);
                break;
        }
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        _canvas.ReleaseMouseCapture();
        if (_tool == "blur" && _draft is Rectangle area)
        {
            var rect = new Rect(Canvas.GetLeft(area), Canvas.GetTop(area), area.Width, area.Height);
            _canvas.Children.Remove(area);
            if (_undo.Count > 0 && ReferenceEquals(_undo.Peek(), area))
                _undo.Pop();
            if (rect.Width > 6 && rect.Height > 6)
                Add(Pixelate(rect));
        }

        _draft = null;
        _stroke = null;
    }

    private void StartText(Point at)
    {
        var box = new TextBox
        {
            Foreground = new SolidColorBrush(_color),
            CaretBrush = new SolidColorBrush(_color),
            Background = new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            FontSize = 9 * _thickness,
            FontWeight = FontWeights.SemiBold,
            FontFamily = Ui.TextFont,
            MinWidth = 60 * _thickness / 3,
            AcceptsReturn = true,
            Padding = new Thickness(2)
        };
        Canvas.SetLeft(box, at.X);
        Canvas.SetTop(box, at.Y - box.FontSize * 0.7);
        _canvas.Children.Add(box);
        _editing = box;
        box.LostKeyboardFocus += (_, _) => CommitText();
        Dispatcher.BeginInvoke(new Action(() => box.Focus()), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Поле ввода превращается в обычную надпись, которая попадёт в снимок.</summary>
    private void CommitText()
    {
        if (_editing is not { } box)
            return;

        _editing = null;
        _canvas.Children.Remove(box);
        if (string.IsNullOrWhiteSpace(box.Text))
            return;

        var label = new TextBlock
        {
            Text = box.Text,
            Foreground = box.Foreground,
            FontSize = box.FontSize,
            FontWeight = box.FontWeight,
            FontFamily = box.FontFamily,
            Padding = new Thickness(4, 2, 4, 2),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 3, ShadowDepth = 1, Opacity = 0.55 }
        };
        Canvas.SetLeft(label, Canvas.GetLeft(box));
        Canvas.SetTop(label, Canvas.GetTop(box));
        Add(label);
    }

    private void Add(UIElement element)
    {
        _canvas.Children.Add(element);
        _undo.Push(element);
    }

    private void Undo()
    {
        CommitText();
        if (_undo.Count > 0)
            _canvas.Children.Remove(_undo.Pop());
    }

    private Geometry ArrowGeometry(Point from, Point to)
    {
        var direction = to - from;
        var length = direction.Length;
        if (length < 1)
            return Geometry.Empty;

        direction.Normalize();
        var normal = new Vector(-direction.Y, direction.X);
        var head = Math.Min(length * 0.45, _thickness * 5.5);
        var neck = to - direction * head;
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(from, false, false);
            context.LineTo(neck, true, true);
            context.BeginFigure(to, true, true);
            context.LineTo(neck + normal * head * 0.5, true, true);
            context.LineTo(neck - normal * head * 0.5, true, true);
        }

        geometry.Freeze();
        return geometry;
    }

    /// <summary>Размытие «квадратиками»: кусок снимка уменьшается и растягивается обратно без сглаживания.</summary>
    private Image Pixelate(Rect area)
    {
        var bounds = Rect.Intersect(area, new Rect(0, 0, _image.PixelWidth, _image.PixelHeight));
        var crop = new CroppedBitmap(_image, new Int32Rect((int)bounds.X, (int)bounds.Y, Math.Max(1, (int)bounds.Width), Math.Max(1, (int)bounds.Height)));
        var block = Math.Max(8, _thickness * 4);
        var small = new TransformedBitmap(crop, new ScaleTransform(1 / block, 1 / block));
        small.Freeze();
        var image = new Image { Source = small, Width = bounds.Width, Height = bounds.Height, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        Canvas.SetLeft(image, bounds.X);
        Canvas.SetTop(image, bounds.Y);
        return image;
    }

    // ── Результат ────────────────────────────────────────────────────────────

    private BitmapSource Render()
    {
        CommitText();
        _sheet.UpdateLayout();
        var bitmap = new RenderTargetBitmap(_image.PixelWidth, _image.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(_sheet);
        bitmap.Freeze();
        return bitmap;
    }

    private void CopyAndClose()
    {
        var result = Render();
        if (!Save(_path, announce: false, bitmap: result))
            return;
        if (!_services.CopyImage(result))
        {
            _services.Notify("Снимок сохранён. Буфер занят, попробуйте скопировать ещё раз.", Icons.Warning, "warn");
            return;
        }
        _services.Notify("Снимок с разметкой в буфере", Icons.Copy);
        Close();
    }

    private bool Save(string path, bool announce = true, BitmapSource? bitmap = null)
    {
        try
        {
            File.WriteAllBytes(path, Ui.EncodePng(bitmap ?? Render()));
            if (announce)
                _services.Notify(new ToastInfo("Снимок сохранён — нажмите, чтобы показать файл", Icons.Save, "ok", 4, () => IslandActions.Reveal(path)));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _services.Notify("Не удалось сохранить: " + ex.Message, Icons.Warning, "error");
            return false;
        }
    }

    private void SaveAs()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "PNG|*.png",
            FileName = System.IO.Path.GetFileName(_path),
            InitialDirectory = System.IO.Path.GetDirectoryName(_path)
        };
        if (dialog.ShowDialog(this) == true)
            Save(dialog.FileName);
    }

    private async Task ReadTextAsync()
    {
        try
        {
            var source = new FormatConvertedBitmap(Render(), PixelFormats.Bgra32, null, 0);
            var pixels = new byte[source.PixelWidth * source.PixelHeight * 4];
            source.CopyPixels(pixels, source.PixelWidth * 4, 0);
            var text = await OcrReader.ReadAsync(new CapturedImage(0, 0, source.PixelWidth, source.PixelHeight, pixels));
            if (text.Length == 0)
            {
                _services.Notify("Текст не найден", Icons.TextScan, "warn");
                return;
            }

            _services.CopyText(text);
            _services.Notify($"Текст скопирован · {text.Length} симв.", Icons.TextScan);
        }
        catch (Exception ex)
        {
            _services.Notify(ex.Message, Icons.Warning, "error");
        }
    }
}
