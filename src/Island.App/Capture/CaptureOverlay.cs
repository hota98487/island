using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Island.App.Controls;
using Island.Platform.Capture;
using Island.Platform.Shell;

namespace Island.App.Capture;

internal enum CaptureMode
{
    /// <summary>Снимок области.</summary>
    Shot,

    /// <summary>Область для распознавания текста.</summary>
    Text,

    /// <summary>Область с QR-кодом.</summary>
    Qr,

    /// <summary>Пипетка: цвет точки.</summary>
    Color
}

internal sealed record CaptureResult(CapturedImage? Image, Color? Color);

/// <summary>
/// Сеанс выбора на экране. Экран «замораживается»: на каждый монитор ложится окно с его снимком,
/// и пользователь выделяет область (или точку) уже на неподвижной картинке.
/// </summary>
internal static class CaptureSession
{
    public static async Task<CaptureResult?> RunAsync(CaptureMode mode)
    {
        var monitors = ScreenCapture.Monitors();
        var shots = await Task.Run(() => monitors.Select(monitor => (Monitor: monitor, Image: ScreenCapture.Capture(monitor))).ToList());

        var completion = new TaskCompletionSource<CaptureResult?>();
        var windows = new List<CaptureOverlay>();
        foreach (var (monitor, image) in shots)
        {
            var window = new CaptureOverlay(monitor, image, mode, result => completion.TrySetResult(result));
            windows.Add(window);
            window.Show();
        }

        // Клавиатуру получает окно под курсором — иначе Esc не дошёл бы.
        var under = ScreenCapture.MonitorAtCursor();
        (windows.FirstOrDefault(window => window.Monitor.Handle == under.Handle) ?? windows.FirstOrDefault())?.TakeFocus();

        var result = await completion.Task;
        foreach (var window in windows)
            window.Close();
        return result;
    }
}

internal sealed class CaptureOverlay : Window
{
    private const int LoupePixels = 13;
    private const double LoupeSize = 130;

    private readonly CapturedImage _image;
    private readonly CaptureMode _mode;
    private readonly Action<CaptureResult?> _done;
    private readonly BitmapSource _bitmap;
    private readonly Path _dim = new() { Fill = new SolidColorBrush(Color.FromArgb(0x70, 0, 0, 0)), IsHitTestVisible = false };
    private readonly Rectangle _frame = new() { Stroke = Brushes.White, StrokeThickness = 1.5, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly Border _size = Badge();
    private readonly Border _hint = Badge();
    private readonly Canvas _layer = new() { IsHitTestVisible = false };
    private readonly Grid _loupe = new() { Width = LoupeSize, Height = LoupeSize + 38, Visibility = Visibility.Collapsed };
    private readonly ImageBrush? _loupeBrush;
    private readonly TextBlock _loupeText = Ui.Label("", 12.5, weight: FontWeights.SemiBold);
    private readonly Border _loupeSwatch = new() { Width = 14, Height = 14, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 7, 0) };
    private Point? _start;
    private bool _finished;

    public CaptureOverlay(ScreenMonitor monitor, CapturedImage image, CaptureMode mode, Action<CaptureResult?> done)
    {
        Monitor = monitor;
        _image = image;
        _mode = mode;
        _done = done;
        _bitmap = Ui.Bitmap(image);

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Background = Brushes.Black;
        Cursor = Cursors.Cross;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = true;
        Left = monitor.Left / monitor.Scale;
        Top = monitor.Top / monitor.Scale;
        Width = monitor.Width / monitor.Scale;
        Height = monitor.Height / monitor.Scale;

        var root = new Grid();
        root.Children.Add(new Image { Source = _bitmap, Stretch = Stretch.Fill });
        root.Children.Add(_dim);
        root.Children.Add(_layer);
        _layer.Children.Add(_frame);
        _layer.Children.Add(_size);
        _size.Visibility = Visibility.Collapsed;

        ((TextBlock)_hint.Child).Text = mode switch
        {
            CaptureMode.Shot => "Выделите область  ·  Esc — отмена",
            CaptureMode.Text => "Выделите текст для распознавания  ·  Esc — отмена",
            CaptureMode.Qr => "Выделите QR-код  ·  Esc — отмена",
            _ => "Щёлкните по точке, чтобы взять цвет  ·  Esc — отмена"
        };
        _hint.HorizontalAlignment = HorizontalAlignment.Center;
        _hint.VerticalAlignment = VerticalAlignment.Top;
        _hint.Margin = new Thickness(0, 28, 0, 0);
        _hint.Padding = new Thickness(14, 8, 14, 8);
        root.Children.Add(_hint);

        if (mode == CaptureMode.Color)
        {
            _dim.Visibility = Visibility.Collapsed;
            _loupeBrush = new ImageBrush(_bitmap) { ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };
            var lens = new Ellipse { Width = LoupeSize, Height = LoupeSize, Fill = _loupeBrush, Stroke = Brushes.White, StrokeThickness = 3, VerticalAlignment = VerticalAlignment.Top };
            RenderOptions.SetBitmapScalingMode(lens, BitmapScalingMode.NearestNeighbor);
            lens.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.5 };
            var cell = LoupeSize / LoupePixels;
            var mark = new Rectangle { Width = cell + 2, Height = cell + 2, Stroke = Brushes.White, StrokeThickness = 1.5, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, (LoupeSize - cell) / 2 - 1, 0, 0) };
            var caption = Badge();
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(_loupeSwatch);
            row.Children.Add(_loupeText);
            caption.Child = row;
            caption.VerticalAlignment = VerticalAlignment.Bottom;
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            _loupe.Children.Add(lens);
            _loupe.Children.Add(mark);
            _loupe.Children.Add(caption);
            _layer.Children.Add(_loupe);
        }

        Content = root;
        SizeChanged += (_, _) => UpdateDim(null);
        SourceInitialized += (_, _) =>
        {
            // Точное положение задаём в физических пикселях: так окно ровно накрывает монитор при любом масштабе.
            var handle = new WindowInteropHelper(this).Handle;
            WindowChrome.Place(handle, monitor.Left, monitor.Top, monitor.Width, monitor.Height);
        };
    }

    public ScreenMonitor Monitor { get; }

    public void TakeFocus()
    {
        Activate();
        Focus();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            Finish(null);
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e) => Finish(null);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var point = e.GetPosition(this);
        if (_mode == CaptureMode.Color)
        {
            var (x, y) = ToPixels(point);
            var (r, g, b) = _image.ColorAt(x, y);
            Finish(new CaptureResult(null, Color.FromRgb(r, g, b)));
            return;
        }

        _start = point;
        _hint.Visibility = Visibility.Collapsed;
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var point = e.GetPosition(this);
        if (_mode == CaptureMode.Color)
        {
            MoveLoupe(point);
            return;
        }

        if (_start is not { } start)
            return;

        var rect = new Rect(start, point);
        UpdateDim(rect);
        _frame.Visibility = Visibility.Visible;
        Canvas.SetLeft(_frame, rect.Left);
        Canvas.SetTop(_frame, rect.Top);
        _frame.Width = rect.Width;
        _frame.Height = rect.Height;

        var (x1, y1) = ToPixels(rect.TopLeft);
        var (x2, y2) = ToPixels(rect.BottomRight);
        ((TextBlock)_size.Child).Text = $"{Math.Abs(x2 - x1)} × {Math.Abs(y2 - y1)}";
        _size.Visibility = Visibility.Visible;
        Canvas.SetLeft(_size, Math.Min(rect.Right + 8, ActualWidth - 110));
        Canvas.SetTop(_size, Math.Min(rect.Bottom + 8, ActualHeight - 36));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_start is not { } start)
            return;

        ReleaseMouseCapture();
        _start = null;
        var rect = new Rect(start, e.GetPosition(this));
        var (x1, y1) = ToPixels(rect.TopLeft);
        var (x2, y2) = ToPixels(rect.BottomRight);
        if (x2 - x1 < 4 || y2 - y1 < 4)
        {
            // Случайный щелчок без протяжки — ждём настоящего выделения.
            _frame.Visibility = Visibility.Collapsed;
            _size.Visibility = Visibility.Collapsed;
            _hint.Visibility = Visibility.Visible;
            UpdateDim(null);
            return;
        }

        Finish(new CaptureResult(_image.Crop(x1, y1, x2 - x1, y2 - y1), null));
    }

    protected override void OnClosed(EventArgs e)
    {
        // Окно закрыли со стороны (Alt+F4) — сеанс всё равно должен завершиться.
        Finish(null);
        base.OnClosed(e);
    }

    private void Finish(CaptureResult? result)
    {
        if (_finished)
            return;

        _finished = true;
        _done(result);
    }

    private (int X, int Y) ToPixels(Point point)
    {
        var x = ActualWidth <= 0 ? 0 : point.X * _image.Width / ActualWidth;
        var y = ActualHeight <= 0 ? 0 : point.Y * _image.Height / ActualHeight;
        return ((int)Math.Clamp(Math.Round(x), 0, _image.Width - 1), (int)Math.Clamp(Math.Round(y), 0, _image.Height - 1));
    }

    /// <summary>Затемнение всего экрана с «окном» на месте выделения.</summary>
    private void UpdateDim(Rect? selection)
    {
        var full = new RectangleGeometry(new Rect(0, 0, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight)));
        _dim.Data = selection is { } rect
            ? new CombinedGeometry(GeometryCombineMode.Exclude, full, new RectangleGeometry(rect))
            : full;
    }

    private void MoveLoupe(Point point)
    {
        if (_loupeBrush is null)
            return;

        var (x, y) = ToPixels(point);
        var half = LoupePixels / 2;
        _loupeBrush.Viewbox = new Rect(x - half, y - half, LoupePixels, LoupePixels);
        var (r, g, b) = _image.ColorAt(x, y);
        var color = Color.FromRgb(r, g, b);
        _loupeText.Text = Ui.Hex(color);
        _loupeSwatch.Background = new SolidColorBrush(color);
        _hint.Visibility = Visibility.Collapsed;
        _loupe.Visibility = Visibility.Visible;

        // Лупа держится справа снизу от курсора и перескакивает на другую сторону у края экрана.
        var left = point.X + 26;
        var top = point.Y + 26;
        if (left + _loupe.Width > ActualWidth - 8)
            left = point.X - 26 - _loupe.Width;
        if (top + _loupe.Height > ActualHeight - 8)
            top = point.Y - 26 - _loupe.Height;
        Canvas.SetLeft(_loupe, left);
        Canvas.SetTop(_loupe, top);
    }

    private static Border Badge() => new()
    {
        Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1C, 0x1C, 0x1E)),
        CornerRadius = new CornerRadius(9),
        Padding = new Thickness(10, 5, 10, 5),
        Child = Ui.Label("", 12.5, weight: FontWeights.Medium),
        IsHitTestVisible = false
    };
}
