using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Island.App.Controls;
using Island.App.Host;
using Island.Core.Activities;
using Island.Platform.Weather;

namespace Island.App.Overlay;

/// <summary>
/// Содержимое свёрнутой пилюли. В каждый момент видна одна «сцена»: покой (персонаж, время,
/// погода), музыка, событие (запись, таймер, загрузка) или уведомление. Ширина пилюли
/// подстраивается под сцену.
/// </summary>
internal sealed class CompactView : Grid
{
    private const double SidePadding = 13;

    private readonly IslandServices _services;

    // Покой
    private readonly StackPanel _idle = Scene();
    private readonly CharacterView _character = new() { Width = 26, Height = 26, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _time = Ui.Label("", 13.5, weight: FontWeights.SemiBold);
    private readonly StackPanel _weather = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(9, 0, 0, 0) };
    private readonly WeatherIcon _weatherIcon = new(17);
    private readonly TextBlock _temperature = Ui.Label("", 13, Ui.Muted, FontWeights.Medium);
    private readonly Ellipse _idleDot = Dot();
    private readonly TextBlock _focusIcon = Ui.Icon(Icons.Moon, 13, Ui.Muted);
    private readonly TextBlock _event = Ui.Label("", 12.5, Ui.Muted, FontWeights.Medium);
    private readonly TextBlock _stats = Ui.Label("", 12, Ui.Muted, FontWeights.Medium);

    // Музыка
    private readonly StackPanel _music = Scene();
    private readonly Border _cover = new() { Width = 24, Height = 24, CornerRadius = new CornerRadius(7), Margin = new Thickness(0, 0, 9, 0) };
    private readonly TextBlock _track = Ui.Label("", 13, weight: FontWeights.Medium);
    private readonly EqualizerBars _bars = new() { Margin = new Thickness(10, 0, 0, 0) };
    private readonly Ellipse _musicDot = Dot();
    private byte[]? _coverBytes;

    // Событие
    private readonly StackPanel _activity = Scene();
    private readonly TextBlock _activityIcon = Ui.Icon("", 14);
    private readonly Ellipse _recordDot = new() { Width = 9, Height = 9, Fill = Ui.Danger, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _activityTitle = Ui.Label("", 13, weight: FontWeights.Medium);
    private readonly TextBlock _activityValue = Ui.Label("", 13, Ui.Muted, FontWeights.SemiBold);

    // Уведомление
    private readonly StackPanel _toastScene = Scene();
    private readonly TextBlock _toastIcon = Ui.Icon("", 14);
    private readonly Border _toastSwatch = new() { Width = 15, Height = 15, CornerRadius = new CornerRadius(5), BorderBrush = Ui.Stroke, BorderThickness = new Thickness(1) };
    private readonly TextBlock _toastText = Ui.Label("", 13, weight: FontWeights.Medium);
    private readonly Border _levelFill = new() { Height = 4, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Border _levelTrack = new() { Width = LevelWidth, Height = 4, CornerRadius = new CornerRadius(2), Background = Ui.ChipHover, Margin = new Thickness(11, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center };

    private const double LevelWidth = 64;

    private StackPanel _shown;
    private ToastInfo? _toast;
    private bool _pulsing;

    public CompactView(IslandServices services)
    {
        _services = services;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Stretch;

        _weather.Children.Add(_weatherIcon);
        _temperature.Margin = new Thickness(4, 0, 0, 0);
        _weather.Children.Add(_temperature);
        _focusIcon.Margin = new Thickness(0, 0, 7, 0);
        _event.Margin = new Thickness(9, 0, 0, 0);
        _event.MaxWidth = 170;
        _stats.Margin = new Thickness(10, 0, 0, 0);
        _stats.FontFamily = Ui.DisplayFont;
        _idle.Children.Add(_focusIcon);
        _idle.Children.Add(_character);
        _idle.Children.Add(_time);
        _idle.Children.Add(_event);
        _idle.Children.Add(_weather);
        _idle.Children.Add(_stats);
        _idle.Children.Add(_idleDot);

        _track.MaxWidth = 214;
        _bars.Fill = Ui.Accent;
        _music.Children.Add(_cover);
        _music.Children.Add(_track);
        _music.Children.Add(_bars);
        _music.Children.Add(_musicDot);

        _activityIcon.Margin = new Thickness(0, 0, 8, 0);
        _recordDot.Margin = new Thickness(1, 0, 9, 0);
        _activityTitle.MaxWidth = 170;
        _activityValue.Margin = new Thickness(9, 0, 0, 0);
        _activityValue.FontFamily = Ui.DisplayFont;
        _activity.Children.Add(_recordDot);
        _activity.Children.Add(_activityIcon);
        _activity.Children.Add(_activityTitle);
        _activity.Children.Add(_activityValue);

        _toastIcon.Margin = new Thickness(0, 0, 8, 0);
        _toastSwatch.Margin = new Thickness(0, 0, 8, 0);
        _toastText.MaxWidth = 330;
        _toastScene.Children.Add(_toastSwatch);
        _toastScene.Children.Add(_toastIcon);
        _toastScene.Children.Add(_toastText);
        _levelTrack.Child = _levelFill;
        _toastScene.Children.Add(_levelTrack);

        foreach (var scene in new[] { _idle, _music, _activity, _toastScene })
        {
            scene.Visibility = Visibility.Collapsed;
            scene.Opacity = 0;
            Children.Add(scene);
        }

        _shown = _idle;
        _idle.Visibility = Visibility.Visible;
        _idle.Opacity = 1;

        services.Ticked += Refresh;
        services.Media.MediaChanged += Refresh;
        services.Hub.Changed += (_, _) => Refresh();
        services.WeatherChanged += Refresh;
        services.Calendar.Changed += Refresh;
        Refresh();
    }

    /// <summary>Ширина пилюли, нужная текущей сцене.</summary>
    public double DesiredPillWidth { get; private set; } = 176;

    public bool NeedsFrames => _character.NeedsFrames || (_shown == _music && _bars.IsMoving);

    public void ApplySettings()
    {
        var options = _services.Settings.Current;
        _character.CharacterId = options.CharacterInPill && !options.FocusMode ? options.CharacterId : "none";
        _bars.Fill = Ui.Accent;
        Refresh();
    }

    public void ShowToast(ToastInfo? toast)
    {
        _toast = toast;
        Refresh();
    }

    /// <param name="cursor">Курсор в координатах окна.</param>
    public void Tick(Point cursor, double level, bool playing, double dt, bool visible)
    {
        if (!visible)
            return;

        if (_shown == _idle && _character.IsVisible && PresentationSource.FromVisual(_character) is not null)
        {
            var window = Window.GetWindow(this);
            var local = window is null ? (Point?)null : window.TranslatePoint(cursor, _character);
            _character.Tick(local, playing ? level : 0, dt);
        }

        if (_shown == _music)
            _bars.Tick(level, playing, dt);
    }

    private void Refresh()
    {
        var options = _services.Settings.Current;
        var track = _services.NowPlaying;
        var activity = _services.Hub.Active.FirstOrDefault(item => item.Kind != ActivityKind.Music);

        StackPanel scene;
        if (_toast is not null)
        {
            scene = _toastScene;
            FillToast(_toast);
        }
        else if (activity is not null)
        {
            scene = _activity;
            FillActivity(activity);
        }
        else if (options.PillShowMusic && !options.FocusMode && track is { HasTrack: true, IsPlaying: true })
        {
            scene = _music;
            _track.Text = track.Artist.Length > 0 ? $"{track.Title} — {track.Artist}" : track.Title;
            if (!ReferenceEquals(_coverBytes, track.Cover))
            {
                _coverBytes = track.Cover;
                var image = Ui.Image(track.Cover, 72);
                _cover.Background = image is null
                    ? Ui.Chip
                    : new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            }
        }
        else
        {
            scene = _idle;
            FillIdle();
        }

        if (activity is null && _pulsing)
        {
            _pulsing = false;
            _recordDot.BeginAnimation(OpacityProperty, null);
        }

        var privacy = _services.Privacy.CameraInUse ? Ui.Green : _services.Privacy.MicrophoneInUse ? Ui.Orange : null;
        foreach (var dot in new[] { _idleDot, _musicDot })
        {
            dot.Visibility = privacy is null ? Visibility.Collapsed : Visibility.Visible;
            if (privacy is not null)
                dot.Fill = privacy;
        }

        Show(scene);
        scene.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        DesiredPillWidth = Math.Max(132, scene.DesiredSize.Width + SidePadding * 2);
    }

    private void FillIdle()
    {
        var options = _services.Settings.Current;
        _time.Text = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);
        _time.Visibility = options.PillShowTime ? Visibility.Visible : Visibility.Collapsed;

        // «Не беспокоить»: в пилюле остаются только луна и время.
        var focus = options.FocusMode;
        _focusIcon.Visibility = focus ? Visibility.Visible : Visibility.Collapsed;

        var now = DateTime.Now;
        var next = options.PillShowNextEvent ? _services.Calendar.Next(now) : null;
        if (next is not null && next.Start - now < TimeSpan.FromMinutes(60))
        {
            var title = next.Title.Length > 22 ? next.Title[..22] + "…" : next.Title;
            _event.Text = $"{next.Start:HH:mm} {title}";
            _event.Foreground = next.Start - now < TimeSpan.FromMinutes(10) ? Ui.Orange : Ui.Muted;
            _event.Visibility = Visibility.Visible;
        }
        else
        {
            _event.Visibility = Visibility.Collapsed;
        }

        if (options.PillShowStats && !focus)
        {
            var stats = _services.Stats;
            _stats.Text = $"ЦП {stats.Cpu}%  ·  ОЗУ {stats.Ram}%";
            _stats.Foreground = stats.Cpu >= 90 || stats.Ram >= 92 ? Ui.Orange : Ui.Muted;
            _stats.Visibility = Visibility.Visible;
        }
        else
        {
            _stats.Visibility = Visibility.Collapsed;
        }

        var report = _services.Weather;
        if (options.PillShowWeather && !focus && report is not null)
        {
            _weather.Visibility = Visibility.Visible;
            _weather.Margin = new Thickness(options.PillShowTime ? 9 : 0, 0, 0, 0);
            _weatherIcon.Set(WeatherReport.Icon(report.Code), report.IsDay);
            _temperature.Text = WeatherReport.Sign(report.Temperature) + "°";
        }
        else
        {
            _weather.Visibility = Visibility.Collapsed;
        }
    }

    private void FillActivity(ActivityModel activity)
    {
        var recording = activity.Kind == ActivityKind.Recording;
        if (recording != _pulsing)
        {
            // Красная точка мягко пульсирует, но только пока она на экране: вечная анимация
            // невидимого элемента всё равно будила бы отрисовку каждый кадр.
            _pulsing = recording;
            _recordDot.BeginAnimation(OpacityProperty, recording
                ? new DoubleAnimation(1, 0.35, TimeSpan.FromSeconds(0.9)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever }
                : null);
        }

        _recordDot.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        _activityIcon.Visibility = recording ? Visibility.Collapsed : Visibility.Visible;
        (_activityIcon.Text, _activityIcon.Foreground) = activity.Kind switch
        {
            ActivityKind.Timer or ActivityKind.Reminder => (Icons.Timer, (Brush)Ui.Orange),
            ActivityKind.Download => (Icons.Download, Ui.Accent),
            ActivityKind.Update => (Icons.Update, Ui.Accent),
            ActivityKind.Pomodoro => (Icons.Focus, Ui.Danger),
            ActivityKind.Break => (Icons.Focus, Ui.Green),
            _ => (Icons.Info, Ui.Text)
        };
        _activityTitle.Text = activity.Title;
        _activityValue.Text = activity.Subtitle ?? "";
        _activityValue.Visibility = string.IsNullOrEmpty(activity.Subtitle) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FillToast(ToastInfo toast)
    {
        _toastText.Text = toast.Text.ReplaceLineEndings(" ");
        _levelTrack.Visibility = toast.Level is null ? Visibility.Collapsed : Visibility.Visible;
        if (toast.Level is { } level)
        {
            _levelFill.Width = LevelWidth * Math.Clamp(level, 0, 1);
            _levelFill.Background = Ui.Accent;
        }

        if (toast.Swatch is { } color)
        {
            _toastSwatch.Visibility = Visibility.Visible;
            _toastSwatch.Background = new SolidColorBrush(color);
            _toastIcon.Visibility = Visibility.Collapsed;
            return;
        }

        _toastSwatch.Visibility = Visibility.Collapsed;
        _toastIcon.Visibility = Visibility.Visible;
        _toastIcon.Text = toast.Glyph;
        _toastIcon.Foreground = toast.Kind switch
        {
            "ok" => Ui.Green,
            "warn" => Ui.Orange,
            "error" => Ui.Danger,
            _ => Ui.Accent
        };
    }

    /// <summary>Смена сцены перекрёстным проявлением.</summary>
    private void Show(StackPanel scene)
    {
        if (ReferenceEquals(scene, _shown))
            return;

        var previous = _shown;
        _shown = scene;
        Ui.Fade(previous, 0, 110, () =>
        {
            if (!ReferenceEquals(previous, _shown))
                previous.Visibility = Visibility.Collapsed;
        });
        scene.Visibility = Visibility.Visible;
        Ui.Fade(scene, 1, 200);
    }

    private static StackPanel Scene() => new()
    {
        Orientation = Orientation.Horizontal,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false
    };

    private static Ellipse Dot() => new()
    {
        Width = 6,
        Height = 6,
        Margin = new Thickness(9, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed
    };
}
