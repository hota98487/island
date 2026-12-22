using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Island.App.Controls;
using Island.App.Overlay;
using Island.Core.Focus;

namespace Island.App.Pages;

/// <summary>
/// Помодоро: кольцо с обратным отсчётом, одна кнопка «старт/пауза», пропуск и сброс,
/// готовые длительности. Отсчёт виден и в свёрнутой пилюле.
/// </summary>
internal sealed class PomodoroPage : PageBase
{
    private static readonly (int Work, int Short, int Long, string Title)[] Presets =
    [
        (25, 5, 15, "25 / 5"),
        (50, 10, 20, "50 / 10"),
        (15, 3, 10, "15 / 3")
    ];

    private readonly ProgressRing _ring = new() { Width = 176, Height = 176 };
    private readonly TextBlock _time = Ui.Label("", 38, weight: FontWeights.SemiBold);
    private readonly TextBlock _phase = Ui.Label("", 13, Ui.Muted);
    private readonly TextBlock _title = Ui.Label("", 18, weight: FontWeights.SemiBold);
    private readonly TextBlock _round = Ui.Label("", 12.5, Ui.Muted);
    private readonly StackPanel _dots = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _today = Ui.Label("", 12, Ui.Faint);
    private readonly Button _toggle;
    private readonly Button _skip;
    private readonly Button _stop;
    private readonly StackPanel _presets = new() { Orientation = Orientation.Horizontal };

    /// <summary>Что уже нарисовано: если не изменилось, дерево элементов не трогаем.</summary>
    private RenderKey _drawn;

    private readonly record struct RenderKey(
        PomodoroPhase Phase,
        bool Paused,
        int Round,
        int Rounds,
        int Completed,
        int CompletedToday,
        int Work,
        int ShortBreak,
        int LongBreak,
        int SettingsRounds);

    public PomodoroPage(PanelView panel) : base(panel, "pomodoro", 224)
    {
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // ── Кольцо с отсчётом ──
        var face = new Grid { Width = 176, Height = 176, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6, 4, 0, 0) };
        face.Children.Add(_ring);
        var center = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _time.FontFamily = Ui.DisplayFont;
        _time.Tabular();
        _time.HorizontalAlignment = HorizontalAlignment.Center;
        _phase.HorizontalAlignment = HorizontalAlignment.Center;
        center.Children.Add(_time);
        center.Children.Add(_phase.Margin(0, -2, 0, 0));
        face.Children.Add(center);
        Root.Children.Add(face.At(0, 0));

        // ── Управление ──
        var side = new StackPanel { Margin = new Thickness(8, 6, 0, 0) };
        side.Children.Add(_title);
        side.Children.Add(_round.Margin(0, 3, 0, 0));
        side.Children.Add(_dots);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 18, 0, 0) };
        _toggle = Ui.ChipButton(Icons.Play, "Начать", () => Act(timer => timer.Toggle(DateTime.Now)));
        _toggle.Padding = new Thickness(16, 8, 16, 8);
        _toggle.Tag = "on";
        buttons.Children.Add(_toggle);
        _skip = Ui.ChipButton(Icons.Next, "Дальше", () => Act(timer => timer.Skip(DateTime.Now)), "Сразу к следующему отрезку");
        _skip.Padding = new Thickness(12, 8, 12, 8);
        _skip.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(_skip);
        _stop = Ui.ChipButton(Icons.Stop, "Сброс", () => Act(timer => timer.Stop(DateTime.Now)), "Остановить и начать цикл заново");
        _stop.Padding = new Thickness(12, 8, 12, 8);
        _stop.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(_stop);
        side.Children.Add(buttons);

        var presetRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 18, 0, 0) };
        presetRow.Children.Add(Ui.Label("Работа / перерыв:", 12, Ui.Faint).Margin(0, 0, 8, 0));
        presetRow.Children.Add(_presets);
        side.Children.Add(presetRow);
        side.Children.Add(_today.Margin(0, 12, 0, 0));
        Root.Children.Add(side.At(0, 1));

        Services.Ticked += () =>
        {
            if (IsShown)
                Render();
        };
    }

    protected override void Shown() => Render();

    public override void ApplySettings()
    {
        if (IsShown)
            Render();
    }

    private void Act(Action<Pomodoro> action)
    {
        action(Services.Pomodoro);
        Panel.Window.PulseEdge(0.5, 60);
        Render();
    }

    private void Render()
    {
        var timer = Services.Pomodoro;
        var now = DateTime.Now;
        var settings = Services.Settings.Current;
        var idle = timer.Phase == PomodoroPhase.Idle;
        var rest = timer.Phase is PomodoroPhase.ShortBreak or PomodoroPhase.LongBreak;

        // Каждую секунду меняются только отсчёт и дуга: это дешёвая часть.
        _time.Text = Pomodoro.Format(timer.Remaining(now));
        _phase.Text = idle ? "готов" : timer.IsPaused ? "пауза" : rest ? "отдых" : "фокус";
        _ring.Fill = rest ? Ui.Green : Ui.Danger;
        _ring.AnimateProgress(timer.Progress(now));

        // Точки раундов, чипы длительностей и кнопки пересобираются только когда изменилась
        // фаза, пауза, счётчик раундов или настройки. Иначе раз в секунду создавались бы заново
        // полтора десятка элементов вместе с их обработчиками.
        var done = timer.Rounds <= 0 ? 0 : timer.Completed % timer.Rounds;
        if (!idle && rest && done == 0 && timer.Completed > 0)
            done = timer.Rounds;

        var key = new RenderKey(
            timer.Phase,
            timer.IsPaused,
            timer.Round,
            timer.Rounds,
            timer.Completed,
            timer.CompletedToday,
            settings.PomodoroWork,
            settings.PomodoroShortBreak,
            settings.PomodoroLongBreak,
            settings.PomodoroRounds);

        if (key == _drawn)
            return;

        _drawn = key;

        _title.Text = idle ? "Помодоро" : Pomodoro.Describe(timer.Phase);
        _round.Text = idle
            ? $"{settings.PomodoroWork} мин работы, {settings.PomodoroShortBreak} мин отдыха, каждый {settings.PomodoroRounds}-й перерыв — {settings.PomodoroLongBreak} мин"
            : $"Раунд {timer.Round} из {timer.Rounds}";
        _round.TextWrapping = idle ? TextWrapping.Wrap : TextWrapping.NoWrap;

        _dots.Children.Clear();
        _dots.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
        for (var i = 0; i < timer.Rounds; i++)
        {
            var current = timer.Phase == PomodoroPhase.Work && i == done;
            _dots.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 9,
                Height = 9,
                Margin = new Thickness(0, 0, 6, 0),
                Fill = i < done ? Ui.Danger : current ? Ui.Orange : Ui.ChipHover
            });
        }

        SetToggle(idle ? Icons.Play : timer.IsPaused ? Icons.Play : Icons.Pause, idle ? "Начать" : timer.IsPaused ? "Продолжить" : "Пауза");
        _skip.IsEnabled = !idle;
        _stop.IsEnabled = !idle;

        _presets.Children.Clear();
        foreach (var preset in Presets)
        {
            var chosen = settings.PomodoroWork == preset.Work && settings.PomodoroShortBreak == preset.Short;
            var chip = Ui.ChipButton(null, preset.Title, () =>
            {
                settings.PomodoroWork = preset.Work;
                settings.PomodoroShortBreak = preset.Short;
                settings.PomodoroLongBreak = preset.Long;
                Services.Settings.Save();
                Render();
            }, $"Работа {preset.Work} мин, перерыв {preset.Short} мин, длинный {preset.Long} мин");
            chip.Tag = chosen ? "on" : null;
            chip.Margin = new Thickness(0, 0, 6, 0);
            _presets.Children.Add(chip);
        }

        _today.Text = timer.CompletedToday switch
        {
            0 => "Сегодня помодоро ещё не было",
            var count => $"Сегодня завершено: {count}"
        };
    }

    private void SetToggle(string glyph, string text)
    {
        if (_toggle.Content is StackPanel { Children: [TextBlock icon, TextBlock label] })
        {
            icon.Text = glyph;
            label.Text = text;
        }
    }
}

/// <summary>Кольцо прогресса: тонкая дорожка и дуга от верхней точки по часовой стрелке.</summary>
internal sealed class ProgressRing : FrameworkElement
{
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress),
        typeof(double),
        typeof(ProgressRing),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private StreamGeometry? _arc;
    private double _arcAmount = double.NaN;
    private double _arcRadius = double.NaN;
    private Pen? _glowPen;
    private Color _glowColor;

    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public Brush Fill { get; set; } = Ui.Accent;

    public double Thickness { get; set; } = 9;

    /// <summary>Плавно доводит дугу до новой доли; при откате (новый отрезок) перескакивает сразу.</summary>
    public void AnimateProgress(double value)
    {
        value = Math.Clamp(value, 0, 1);
        if (value < Progress - 0.02 || Math.Abs(value - Progress) < 0.0004)
        {
            BeginAnimation(ProgressProperty, null);
            Progress = value;
            return;
        }

        BeginAnimation(ProgressProperty, new DoubleAnimation(value, TimeSpan.FromMilliseconds(650)) { EasingFunction = Ui.EaseOut });
    }

    protected override void OnRender(DrawingContext context)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= Thickness * 2)
            return;

        var radius = (size - Thickness) / 2;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        // Лёгкий приподнятый циферблат внутри кольца даёт глубину даже на стартовом экране.
        context.DrawEllipse(Ui.CardBack, null, center, radius - Thickness / 2 - 2, radius - Thickness / 2 - 2);
        context.DrawEllipse(null, new Pen(Ui.Chip, Thickness), center, radius, radius);

        var amount = Math.Clamp(Progress, 0, 1);
        if (amount <= 0.0005)
            return;

        var pen = new Pen(Fill, Thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        if (Fill is SolidColorBrush solid)
            GlowPen(solid.Color);

        if (amount >= 0.9995)
        {
            if (_glowPen is not null)
                context.DrawEllipse(null, _glowPen, center, radius, radius);
            context.DrawEllipse(null, pen, center, radius, radius);
            return;
        }

        if (_arc is null || _arcAmount != amount || _arcRadius != radius)
        {
            var angle = amount * 2 * Math.PI;
            var start = new Point(center.X, center.Y - radius);
            var end = new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle));
            var geometry = new StreamGeometry();
            using (var stream = geometry.Open())
            {
                stream.BeginFigure(start, isFilled: false, isClosed: false);
                stream.ArcTo(end, new Size(radius, radius), 0, amount > 0.5, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
            }

            geometry.Freeze();
            _arc = geometry;
            _arcAmount = amount;
            _arcRadius = radius;
        }

        if (_glowPen is not null)
            context.DrawGeometry(null, _glowPen, _arc);
        context.DrawGeometry(null, pen, _arc);
    }

    private void GlowPen(Color color)
    {
        if (_glowPen is not null && _glowColor == color)
            return;

        var brush = new SolidColorBrush(Color.FromArgb(0x30, color.R, color.G, color.B));
        brush.Freeze();
        var glow = new Pen(brush, Thickness + 7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        glow.Freeze();
        _glowPen = glow;
        _glowColor = color;
    }
}
