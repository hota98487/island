using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Island.Core.Lyrics;

namespace Island.App.Controls;

/// <summary>
/// Текст песни в такт. Текущая строка яркая и чуть крупнее, соседние приглушены;
/// при смене строки столбец плавно прокручивается так, чтобы она стояла по центру.
/// Щелчок по строке перематывает трек к ней.
/// </summary>
public sealed class LyricsView : Grid
{
    private const double FontSize = 14.5;

    private readonly Canvas _canvas = new();
    private readonly StackPanel _lines = new();
    private readonly TranslateTransform _scroll = new();
    private LyricsDocument _document = LyricsDocument.Empty;
    private int _current = int.MinValue;

    public LyricsView()
    {
        ClipToBounds = true;
        _lines.RenderTransform = _scroll;
        _canvas.Children.Add(_lines);
        Children.Add(_canvas);

        // Сверху и снизу строки растворяются, а не обрезаются.
        var mask = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        mask.GradientStops.Add(new GradientStop(Colors.Transparent, 0.07));
        mask.GradientStops.Add(new GradientStop(Colors.Black, 0.33));
        mask.GradientStops.Add(new GradientStop(Colors.Black, 0.67));
        mask.GradientStops.Add(new GradientStop(Colors.Transparent, 0.93));
        mask.Freeze();
        OpacityMask = mask;

        SizeChanged += (_, _) =>
        {
            _lines.Width = ActualWidth;
            _current = int.MinValue;
        };
    }

    /// <summary>Сдвиг текста относительно звука из настроек.</summary>
    public TimeSpan Offset { get; set; }

    public LyricsDocument Document => _document;

    /// <summary>Пользователь щёлкнул по строке: перемотать к её времени.</summary>
    public event Action<TimeSpan>? SeekRequested;

    public void SetDocument(LyricsDocument document)
    {
        if (ReferenceEquals(document, _document))
            return;

        _document = document;
        _current = int.MinValue;
        _lines.Children.Clear();
        _scroll.BeginAnimation(TranslateTransform.YProperty, null);
        _scroll.Y = 0;

        // Сглаживание текста в кэше: при прокрутке буквы не «прыгают» по пикселям.
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        _lines.CacheMode = document.IsEmpty ? null : new BitmapCache { RenderAtScale = scale, SnapsToDevicePixels = false, EnableClearType = false };

        foreach (var line in document.Lines)
        {
            var text = line.Text.Length == 0 ? "♪" : line.Text;
            var block = new TextBlock
            {
                Text = text,
                FontSize = FontSize,
                FontFamily = Ui.DisplayFont,
                FontWeight = FontWeights.SemiBold,
                Foreground = Ui.Text,
                TextWrapping = TextWrapping.Wrap,
                Opacity = document.Synced ? 0.3 : 0.72,
                Margin = new Thickness(0, 4.5, 14, 4.5),
                RenderTransformOrigin = new Point(0, 0.5),
                RenderTransform = new ScaleTransform(1, 1),
                Cursor = document.Synced ? Cursors.Hand : null
            };

            if (document.Synced)
            {
                var time = line.Time;
                block.MouseLeftButtonUp += (_, args) =>
                {
                    SeekRequested?.Invoke(time);
                    args.Handled = true;
                };
            }

            _lines.Children.Add(block);
        }
    }

    /// <param name="position">Позиция трека.</param>
    /// <param name="progress">Доля проигранного 0..1 — по ней прокручивается текст без тайминга.</param>
    public void SetPosition(TimeSpan position, double progress)
    {
        if (_document.IsEmpty || ActualHeight <= 0)
            return;

        if (!_lines.IsMeasureValid || !_lines.IsArrangeValid || _lines.ActualHeight <= 0)
        {
            _lines.Width = ActualWidth;
            _lines.UpdateLayout();
        }

        if (!_document.Synced)
        {
            // Без тайминга просто ведём текст вместе с треком.
            var travel = Math.Max(0, _lines.ActualHeight - ActualHeight * 0.5);
            ScrollTo(ActualHeight * 0.25 - travel * Math.Clamp(progress, 0, 1), 900);
            return;
        }

        var index = _document.IndexAt(position - Offset);
        if (index == _current)
            return;

        var first = _current == int.MinValue;
        _current = index;
        for (var i = 0; i < _lines.Children.Count; i++)
        {
            var block = (TextBlock)_lines.Children[i];
            var distance = Math.Abs(i - Math.Max(index, 0));
            var active = i == index;
            var opacity = active ? 1 : distance == 1 ? 0.48 : 0.26;
            var scale = active ? 1.06 : 1;
            if (first)
            {
                block.BeginAnimation(OpacityProperty, null);
                block.Opacity = opacity;
                ((ScaleTransform)block.RenderTransform).ScaleX = scale;
                ((ScaleTransform)block.RenderTransform).ScaleY = scale;
                continue;
            }

            // Анимируются только строки рядом с текущей: остальные уже в нужном состоянии.
            if (distance > 3 && Math.Abs(block.Opacity - opacity) < 0.01)
                continue;

            block.BeginAnimation(OpacityProperty, new DoubleAnimation(opacity, TimeSpan.FromMilliseconds(260)));
            var transform = (ScaleTransform)block.RenderTransform;
            transform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, TimeSpan.FromMilliseconds(300)) { EasingFunction = Ui.EaseOut });
            transform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale, TimeSpan.FromMilliseconds(300)) { EasingFunction = Ui.EaseOut });
        }

        var anchor = (TextBlock)_lines.Children[Math.Clamp(index, 0, _lines.Children.Count - 1)];
        var center = anchor.TranslatePoint(new Point(0, anchor.ActualHeight / 2), _lines).Y;
        ScrollTo(ActualHeight / 2 - center, first ? 0 : 460);
    }

    private void ScrollTo(double y, int milliseconds)
    {
        if (milliseconds <= 0)
        {
            _scroll.BeginAnimation(TranslateTransform.YProperty, null);
            _scroll.Y = y;
            return;
        }

        if (Math.Abs(_scroll.Y - y) < 0.5)
            return;

        _scroll.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(y, TimeSpan.FromMilliseconds(milliseconds)) { EasingFunction = Ui.EaseOut });
    }
}

/// <summary>
/// Полоса прогресса трека. При наведении утолщается и показывает ручку;
/// щелчок или перетаскивание перематывает.
/// </summary>
public sealed class ScrubBar : FrameworkElement
{
    private static readonly Brush Track = new SolidColorBrush(Color.FromArgb(0x38, 255, 255, 255));

    private double _value;
    private double _drag = -1;
    private bool _hover;

    public ScrubBar()
    {
        Height = 16;
        Cursor = Cursors.Hand;
    }

    /// <summary>Доля проигранного, 0..1.</summary>
    public double Value
    {
        get => _value;
        set
        {
            var clamped = Math.Clamp(value, 0, 1);
            if (Math.Abs(clamped - _value) < 0.0004)
                return;
            _value = clamped;
            if (_drag < 0)
                InvalidateVisual();
        }
    }

    public bool CanSeek { get; set; }

    public bool IsDragging => _drag >= 0;

    /// <summary>Доля, на которую указывает перетаскивание, пока кнопка зажата.</summary>
    public event Action<double>? Preview;

    public event Action<double>? Seek;

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        _hover = true;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _hover = false;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!CanSeek)
            return;

        CaptureMouse();
        _drag = Fraction(e.GetPosition(this).X);
        Preview?.Invoke(_drag);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_drag < 0)
            return;

        _drag = Fraction(e.GetPosition(this).X);
        Preview?.Invoke(_drag);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag < 0)
            return;

        var target = _drag;
        _drag = -1;
        ReleaseMouseCapture();
        _value = target;
        Seek?.Invoke(target);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnRender(DrawingContext context)
    {
        // Прозрачная подложка на всю высоту: попасть по тонкой полосе мышью было бы трудно.
        context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));

        var active = (_hover || _drag >= 0) && CanSeek;
        var thickness = active ? 6 : 4;
        var top = (ActualHeight - thickness) / 2;
        var value = _drag >= 0 ? _drag : _value;
        context.DrawRoundedRectangle(Track, null, new Rect(0, top, ActualWidth, thickness), thickness / 2.0, thickness / 2.0);

        var filled = ActualWidth * value;
        if (filled > 0.5)
            context.DrawRoundedRectangle(Ui.Accent, null, new Rect(0, top, Math.Max(thickness, filled), thickness), thickness / 2.0, thickness / 2.0);

        if (active)
            context.DrawEllipse(Brushes.White, null, new Point(Math.Clamp(filled, 6, ActualWidth - 6), ActualHeight / 2), 6, 6);
    }

    private double Fraction(double x) => ActualWidth <= 0 ? 0 : Math.Clamp(x / ActualWidth, 0, 1);
}
