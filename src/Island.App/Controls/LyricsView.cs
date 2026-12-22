using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
    private readonly List<(Border Row, TextBlock Text)> _rows = [];
    private LyricsDocument _document = LyricsDocument.Empty;
    private int _current = int.MinValue;
    private double _scrollTarget = double.NaN;
    private Color _cachedTextColor;
    private Color _cachedAccentColor;
    private SolidColorBrush? _activeBrush;

    public LyricsView()
    {
        ClipToBounds = true;
        _lines.RenderTransform = _scroll;
        _canvas.Children.Add(_lines);
        Children.Add(_canvas);

        // Сверху и снизу строки мягко растворяются, сохраняя максимум читаемой высоты.
        var mask = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        mask.GradientStops.Add(new GradientStop(Colors.Transparent, 0.0));
        mask.GradientStops.Add(new GradientStop(Colors.Black, 0.26));
        mask.GradientStops.Add(new GradientStop(Colors.Black, 0.80));
        mask.GradientStops.Add(new GradientStop(Colors.Transparent, 1.0));
        mask.Freeze();
        OpacityMask = mask;

        SizeChanged += (_, _) =>
        {
            _lines.Width = ActualWidth;
            _current = int.MinValue;
            _scrollTarget = double.NaN;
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
        _scrollTarget = double.NaN;
        _lines.Children.Clear();
        _rows.Clear();
        _scroll.BeginAnimation(TranslateTransform.YProperty, null);
        _scroll.Y = 0;

        for (var i = 0; i < document.Lines.Count; i++)
        {
            var line = document.Lines[i];
            var text = line.Text.Length == 0 ? "♪" : line.Text;
            var block = new TextBlock
            {
                Text = text,
                FontSize = FontSize,
                FontFamily = Ui.DisplayFont,
                FontWeight = FontWeights.SemiBold,
                Foreground = Ui.Text,
                TextWrapping = TextWrapping.Wrap,
                Opacity = document.Synced ? 0.3 : 0.76,
                RenderTransformOrigin = new Point(0, 0.5),
                RenderTransform = new ScaleTransform(1, 1)
            };

            var row = new Border
            {
                Child = block,
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 2.5, 6, 2.5),
                Margin = new Thickness(-6, 2, 10, 2),
                Background = Brushes.Transparent,
                Cursor = document.Synced ? Cursors.Hand : null
            };

            if (document.Synced)
            {
                var lineIndex = i;
                var time = line.Time;
                row.MouseEnter += (_, _) =>
                {
                    row.Background = Ui.Chip;
                    if (lineIndex != _current)
                        block.BeginAnimation(OpacityProperty, new DoubleAnimation(0.84, TimeSpan.FromMilliseconds(120)));
                };
                row.MouseLeave += (_, _) =>
                {
                    row.Background = Brushes.Transparent;
                    if (lineIndex != _current)
                    {
                        var distance = Math.Abs(lineIndex - Math.Max(_current, 0));
                        var targetOpacity = distance == 1 ? 0.48 : 0.26;
                        block.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOpacity, TimeSpan.FromMilliseconds(160)));
                    }
                };
                row.MouseLeftButtonUp += (_, args) =>
                {
                    SeekRequested?.Invoke(time);
                    args.Handled = true;
                };
            }

            _rows.Add((row, block));
            _lines.Children.Add(row);
        }
    }

    /// <param name="position">Позиция трека.</param>
    /// <param name="progress">Доля проигранного 0..1 — по ней прокручивается текст без тайминга.</param>
    public void SetPosition(TimeSpan position, double progress)
    {
        if (_document.IsEmpty || ActualHeight <= 0 || _rows.Count == 0)
            return;

        if (!_lines.IsMeasureValid || !_lines.IsArrangeValid || _lines.ActualHeight <= 0)
        {
            _lines.Width = ActualWidth;
            _lines.UpdateLayout();
        }

        if (!_document.Synced)
        {
            // Без тайминга плавно ведём текст за треком, не перезапуская анимацию на мелких шагах.
            var travel = Math.Max(0, _lines.ActualHeight - ActualHeight * 0.5);
            var target = ActualHeight * 0.25 - travel * Math.Clamp(progress, 0, 1);
            if (double.IsNaN(_scrollTarget))
                ScrollTo(target, 0);
            else if (Math.Abs(target - _scrollTarget) >= 2.0)
                ScrollTo(target, 700);
            return;
        }

        var index = _document.IndexAt(position - Offset);
        if (index == _current)
            return;

        var first = _current == int.MinValue;
        _current = index;
        var activeBrush = ActiveForeground();
        for (var i = 0; i < _rows.Count; i++)
        {
            var (row, block) = _rows[i];
            var distance = Math.Abs(i - Math.Max(index, 0));
            var active = i == index;
            var opacity = active ? 1.0 : row.IsMouseOver ? 0.84 : distance == 1 ? 0.48 : 0.26;
            var scale = active ? 1.06 : 1.0;
            var targetWeight = active ? FontWeights.Bold : FontWeights.SemiBold;
            var targetBrush = active ? activeBrush : Ui.Text;

            if (first)
            {
                block.BeginAnimation(OpacityProperty, null);
                block.Opacity = opacity;
                block.FontWeight = targetWeight;
                block.Foreground = targetBrush;
                ((ScaleTransform)block.RenderTransform).ScaleX = scale;
                ((ScaleTransform)block.RenderTransform).ScaleY = scale;
                continue;
            }

            // Анимируются только строки рядом с текущей (и те, что сбрасываются после перемотки).
            if (distance > 3 && Math.Abs(block.Opacity - opacity) < 0.01 && block.FontWeight == targetWeight && ReferenceEquals(block.Foreground, targetBrush))
                continue;

            block.FontWeight = targetWeight;
            block.Foreground = targetBrush;
            block.BeginAnimation(OpacityProperty, new DoubleAnimation(opacity, TimeSpan.FromMilliseconds(260)));
            var transform = (ScaleTransform)block.RenderTransform;
            transform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, TimeSpan.FromMilliseconds(300)) { EasingFunction = Ui.EaseOut });
            transform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale, TimeSpan.FromMilliseconds(300)) { EasingFunction = Ui.EaseOut });
        }

        var anchor = _rows[Math.Clamp(index, 0, _rows.Count - 1)].Row;
        var center = anchor.TranslatePoint(new Point(0, anchor.ActualHeight / 2), _lines).Y;
        ScrollTo(ActualHeight / 2 - center, first ? 0 : 460);
    }

    private Brush ActiveForeground()
    {
        var textColor = Ui.Text.Color;
        var accentColor = Ui.AccentColor;
        if (_activeBrush is null || _cachedTextColor != textColor || _cachedAccentColor != accentColor)
        {
            _cachedTextColor = textColor;
            _cachedAccentColor = accentColor;
            var brush = new SolidColorBrush(Ui.Mix(textColor, accentColor, 0.20));
            brush.Freeze();
            _activeBrush = brush;
        }

        return _activeBrush;
    }

    private void ScrollTo(double y, int milliseconds)
    {
        _scrollTarget = y;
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
/// Полоса прогресса трека. При наведении утолщается, плавно показывает ручку и подсказку времени;
/// щелчок или перетаскивание перематывает.
/// </summary>
public sealed class ScrubBar : FrameworkElement
{
    private static readonly DependencyProperty ThumbScaleProperty = DependencyProperty.Register(
        nameof(ThumbScale),
        typeof(double),
        typeof(ScrubBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Pen ThumbBorderDark = FrozenPen(Color.FromArgb(0x2A, 0x00, 0x00, 0x00), 1.0);
    private static readonly Pen ThumbBorderLight = FrozenPen(Color.FromArgb(0x4A, 0x00, 0x00, 0x00), 1.0);

    private static Brush Track => Ui.Track;

    private readonly ToolTip _hoverTip;
    private double _value;
    private double _drag = -1;
    private bool _hover;
    private Brush? _accentBrush;

    public ScrubBar()
    {
        Height = 16;
        Cursor = Cursors.Hand;
        _hoverTip = new ToolTip
        {
            Placement = PlacementMode.Relative,
            PlacementTarget = this,
            VerticalOffset = -30,
            IsHitTestVisible = false
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
                _hoverTip.IsOpen = false;
        };
        Unloaded += (_, _) => _hoverTip.IsOpen = false;
    }

    private double ThumbScale
    {
        get => (double)GetValue(ThumbScaleProperty);
        set => SetValue(ThumbScaleProperty, value);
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

    /// <summary>Длительность трека для подсказки времени при наведении на полосу.</summary>
    public TimeSpan Duration { get; set; }

    /// <summary>Пользовательский цвет заполненной полосы (например, доминирующий цвет обложки).</summary>
    public Brush? AccentBrush
    {
        get => _accentBrush;
        set
        {
            if (ReferenceEquals(_accentBrush, value))
                return;
            _accentBrush = value;
            InvalidateVisual();
        }
    }

    public bool IsDragging => _drag >= 0;

    /// <summary>Доля, на которую указывает перетаскивание, пока кнопка зажата.</summary>
    public event Action<double>? Preview;

    public event Action<double>? Seek;

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        _hover = true;
        AnimateThumb(CanSeek ? (_drag >= 0 ? 1.15 : 1.0) : 0.0);
        UpdateHoverTip(e.GetPosition(this).X);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _hover = false;
        if (_drag < 0)
        {
            _hoverTip.IsOpen = false;
            AnimateThumb(0.0);
        }
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!CanSeek)
            return;

        CaptureMouse();
        var x = e.GetPosition(this).X;
        _drag = Fraction(x);
        AnimateThumb(1.15);
        UpdateHoverTip(x);
        Preview?.Invoke(_drag);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var x = e.GetPosition(this).X;
        if (_drag >= 0)
        {
            _drag = Fraction(x);
            UpdateHoverTip(x);
            Preview?.Invoke(_drag);
            InvalidateVisual();
            return;
        }

        if (_hover)
            UpdateHoverTip(x);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag < 0)
            return;

        var target = _drag;
        _drag = -1;
        ReleaseMouseCapture();
        _value = target;
        AnimateThumb(_hover && CanSeek ? 1.0 : 0.0);
        if (!_hover)
            _hoverTip.IsOpen = false;
        Seek?.Invoke(target);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag >= 0)
        {
            _drag = -1;
            _hoverTip.IsOpen = false;
            AnimateThumb(_hover && CanSeek ? 1.0 : 0.0);
            InvalidateVisual();
        }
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
            context.DrawRoundedRectangle(_accentBrush ?? Ui.Accent, null, new Rect(0, top, Math.Max(thickness, filled), thickness), thickness / 2.0, thickness / 2.0);

        var thumbRadius = 6.0 * ThumbScale;
        if (thumbRadius > 0.4 && CanSeek && ActualWidth > 12)
        {
            var border = Ui.IsLight ? ThumbBorderLight : ThumbBorderDark;
            context.DrawEllipse(Brushes.White, border, new Point(Math.Clamp(filled, 6, ActualWidth - 6), ActualHeight / 2), thumbRadius, thumbRadius);
        }
    }

    private void AnimateThumb(double to)
    {
        BeginAnimation(ThumbScaleProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(110)) { EasingFunction = Ui.EaseOut });
    }

    private void UpdateHoverTip(double x)
    {
        if (!CanSeek || Duration <= TimeSpan.Zero || ActualWidth <= 0)
        {
            _hoverTip.IsOpen = false;
            return;
        }

        var fraction = Fraction(x);
        _hoverTip.Content = Ui.Clock(Duration * fraction);
        _hoverTip.HorizontalOffset = Math.Clamp(x - 20, 0, Math.Max(0, ActualWidth - 40));
        if (!_hoverTip.IsOpen)
            _hoverTip.IsOpen = true;
    }

    private double Fraction(double x) => ActualWidth <= 0 ? 0 : Math.Clamp(x / ActualWidth, 0, 1);

    private static Pen FrozenPen(Color color, double thickness)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }
}
