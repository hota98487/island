using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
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
    private const double LevelWidth = 64;

    private static readonly SolidColorBrush DarkCoverRim = Freeze(new SolidColorBrush(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)));
    private static readonly SolidColorBrush LightCoverRim = Freeze(new SolidColorBrush(Color.FromArgb(0x24, 0x00, 0x00, 0x00)));

    private readonly IslandServices _services;

    // Покой
    private readonly StackPanel _idle = Scene();
    private readonly CharacterView _character = new() { Width = 26, Height = 26, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _time = Ui.Tabular(Ui.Label("", 13.5, weight: FontWeights.SemiBold));
    private readonly StackPanel _weather = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(9, 0, 0, 0) };
    private readonly WeatherIcon _weatherIcon = new(17);
    private readonly TextBlock _temperature = Ui.Label("", 13, Ui.Muted, FontWeights.Medium);
    private readonly Ellipse _idleDot = Dot();
    private readonly TextBlock _focusIcon = Ui.Icon(Icons.Moon, 13, Ui.Muted);
    private readonly TextBlock _event = Ui.Label("", 12.5, Ui.Muted, FontWeights.Medium);
    private readonly TextBlock _stats = Ui.Tabular(Ui.Label("", 12, Ui.Muted, FontWeights.Medium));

    // Музыка
    private readonly StackPanel _music = Scene();
    private readonly Border _cover = new()
    {
        Width = 24,
        Height = 24,
        CornerRadius = new CornerRadius(7),
        Margin = new Thickness(0, 0, 9, 0),
        BorderThickness = new Thickness(1)
    };
    private readonly TextBlock _track = Ui.Label("", 13, weight: FontWeights.Medium);
    private readonly Run _trackTitle = new() { FontWeight = FontWeights.Medium, Foreground = Ui.Text };
    private readonly Run _trackArtist = new() { FontWeight = FontWeights.Normal, Foreground = Ui.Muted };
    private readonly EqualizerBars _bars = new() { Margin = new Thickness(10, 0, 0, 0) };
    private readonly Ellipse _musicDot = Dot();
    private byte[]? _coverBytes;
    private Brush? _coverAccent;

    // Событие
    private readonly StackPanel _activity = Scene();
    private readonly TextBlock _activityIcon = Ui.Icon("", 14);
    private readonly Ellipse _recordDot = new() { Width = 9, Height = 9, Fill = Ui.Danger, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _activityTitle = Ui.Label("", 13, weight: FontWeights.Medium);
    private readonly TextBlock _activityValue = Ui.Tabular(Ui.Label("", 13, Ui.Muted, FontWeights.SemiBold));
    private readonly Ellipse _activityDot = Dot();

    // Уведомление
    private readonly StackPanel _toastScene = Scene();
    private readonly TextBlock _toastIcon = Ui.Icon("", 14);
    private readonly Border _toastSwatch = new() { Width = 15, Height = 15, CornerRadius = new CornerRadius(5), BorderBrush = Ui.Stroke, BorderThickness = new Thickness(1) };
    private readonly TextBlock _toastText = Ui.Label("", 13, weight: FontWeights.Medium);
    private readonly Border _levelFill = new() { Height = 4, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Border _levelTrack = new() { Width = LevelWidth, Height = 4, CornerRadius = new CornerRadius(2), Background = Ui.ChipHover, Margin = new Thickness(11, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Ellipse _toastDot = Dot();

    private readonly Ellipse[] _privacyDots;
    private StackPanel _shown;
    private ToastInfo? _toast;
    private Color? _lastSwatch;
    private bool _pulsing;
    private bool _compactVisible = true;
    private bool _dirty = true;

    // Что уже показано в сцене покоя: текст переписывается только при смене значений.
    private int _clockMinute = -1;
    private int _clockHour = -1;
    private DateTime _eventStart = DateTime.MinValue;
    private string? _eventTitle;
    private bool _eventSoon;
    private int _weatherCode = int.MinValue;
    private double _weatherTemperature = double.NaN;
    private bool _weatherDay;
    private int _statsCpu = -1;
    private int _statsRam = -1;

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
        _track.Inlines.Add(_trackTitle);
        _track.Inlines.Add(_trackArtist);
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
        _activity.Children.Add(_activityDot);

        _toastIcon.Margin = new Thickness(0, 0, 8, 0);
        _toastSwatch.Margin = new Thickness(0, 0, 8, 0);
        _toastText.MaxWidth = 330;
        _toastScene.Children.Add(_toastSwatch);
        _toastScene.Children.Add(_toastIcon);
        _toastScene.Children.Add(_toastText);
        _levelTrack.Child = _levelFill;
        _toastScene.Children.Add(_levelTrack);
        _toastScene.Children.Add(_toastDot);

        _privacyDots = [_idleDot, _musicDot, _activityDot, _toastDot];

        foreach (var scene in new[] { _idle, _music, _activity, _toastScene })
        {
            scene.Visibility = Visibility.Collapsed;
            scene.Opacity = 0;
            Children.Add(scene);
        }

        _shown = _idle;
        _idle.Visibility = Visibility.Visible;
        _idle.Opacity = 1;

        services.Ticked += () => Refresh(force: false);
        services.Media.MediaChanged += () => Refresh(force: false);
        services.Hub.Changed += (_, _) => Refresh(force: false);
        services.WeatherChanged += () => Refresh(force: false);
        services.Calendar.Changed += () => Refresh(force: false);
        _cover.BorderBrush = Ui.IsLight ? LightCoverRim : DarkCoverRim;
        Ui.ThemeChanged += () =>
        {
            _cover.BorderBrush = Ui.IsLight ? LightCoverRim : DarkCoverRim;
            Refresh(force: false);
        };
        Refresh(force: true);
    }

    /// <summary>Ширина пилюли, нужная текущей сцене.</summary>
    public double DesiredPillWidth { get; private set; } = 176;

    public bool NeedsFrames => _character.NeedsFrames || (_shown == _music && _bars.IsMoving);

    public void SetPowerSaving(bool saving) => _character.PowerSaving = saving;

    public void ApplySettings()
    {
        var options = _services.Settings.Current;
        _character.CharacterId = options.CharacterInPill && !options.FocusMode ? options.CharacterId : "none";
        _bars.Fill = _coverAccent ?? Ui.Accent;
        Refresh(force: true);
    }

    public void ShowToast(ToastInfo? toast)
    {
        _toast = toast;
        Refresh(force: true);
    }

    /// <param name="cursor">Курсор в координатах окна.</param>
    public void Tick(Point cursor, double level, bool playing, double dt, bool visible)
    {
        if (visible != _compactVisible)
        {
            _compactVisible = visible;
            if (visible && _dirty)
                Refresh(force: false);
        }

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

    private void Refresh(bool force)
    {
        if (!force && !_compactVisible)
        {
            _dirty = true;
            return;
        }

        _dirty = false;
        var options = _services.Settings.Current;
        var track = _services.NowPlaying;
        var activity = PrimaryActivity();

        var changed = force;
        StackPanel scene;
        if (_toast is not null)
        {
            scene = _toastScene;
            changed |= FillToast(_toast);
        }
        else if (activity is not null)
        {
            scene = _activity;
            changed |= FillActivity(activity);
        }
        else if (options.PillShowMusic && !options.FocusMode && track is { HasTrack: true, IsPlaying: true })
        {
            scene = _music;
            changed |= FillMusic(track);
        }
        else
        {
            scene = _idle;
            changed |= FillIdle();
        }

        if (activity is null && _pulsing)
        {
            _pulsing = false;
            _recordDot.BeginAnimation(OpacityProperty, null);
        }

        var privacy = _services.Privacy.CameraInUse ? Ui.Green : _services.Privacy.MicrophoneInUse ? Ui.Orange : null;
        var dotVisibility = privacy is null ? Visibility.Collapsed : Visibility.Visible;
        for (var i = 0; i < _privacyDots.Length; i++)
        {
            var dot = _privacyDots[i];
            if (dot.Visibility != dotVisibility)
            {
                dot.Visibility = dotVisibility;
                changed = true;
            }
            if (privacy is not null && !ReferenceEquals(dot.Fill, privacy))
                dot.Fill = privacy;
        }

        var sceneSwitched = !ReferenceEquals(scene, _shown);
        Show(scene);
        if (changed || sceneSwitched)
        {
            scene.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            DesiredPillWidth = Math.Max(132, scene.DesiredSize.Width + SidePadding * 2);
        }
    }

    private bool FillMusic(Core.Media.MediaSnapshot track)
    {
        var changed = false;
        if (_trackTitle.Text != track.Title)
        {
            _trackTitle.Text = track.Title;
            changed = true;
        }

        var artistPart = track.Artist.Length > 0 ? " — " + track.Artist : "";
        if (_trackArtist.Text != artistPart)
        {
            _trackArtist.Text = artistPart;
            changed = true;
        }

        if (!ReferenceEquals(_coverBytes, track.Cover))
        {
            _coverBytes = track.Cover;
            var image = Ui.Image(track.Cover, 72);
            if (image is null)
            {
                _cover.Background = Ui.Chip;
                _coverAccent = null;
            }
            else
            {
                var brush = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
                brush.Freeze();
                _cover.Background = brush;
                if (Ui.ExtractDominantColor(image) is { } dominant)
                {
                    var accent = new SolidColorBrush(dominant);
                    accent.Freeze();
                    _coverAccent = accent;
                }
                else
                {
                    _coverAccent = null;
                }
            }

            _bars.Fill = _coverAccent ?? Ui.Accent;
        }

        return changed;
    }

    private bool FillIdle()
    {
        var changed = false;
        var options = _services.Settings.Current;
        var now = DateTime.Now;

        changed |= SetVisibility(_time, options.PillShowTime ? Visibility.Visible : Visibility.Collapsed);
        if (options.PillShowTime && (now.Minute != _clockMinute || now.Hour != _clockHour))
        {
            _clockMinute = now.Minute;
            _clockHour = now.Hour;
            changed |= SetText(_time, now.ToString("HH:mm", CultureInfo.InvariantCulture));
        }

        // «Не беспокоить»: в пилюле остаются только луна и время.
        var focus = options.FocusMode;
        changed |= SetVisibility(_focusIcon, focus ? Visibility.Visible : Visibility.Collapsed);

        var next = options.PillShowNextEvent ? _services.Calendar.Next(now) : null;
        var showEvent = next is not null && next.Start - now < TimeSpan.FromMinutes(60);
        changed |= SetVisibility(_event, showEvent ? Visibility.Visible : Visibility.Collapsed);
        if (showEvent && next is not null)
        {
            var soon = next.Start - now < TimeSpan.FromMinutes(10);
            if (next.Start != _eventStart || next.Title != _eventTitle || soon != _eventSoon)
            {
                _eventStart = next.Start;
                _eventTitle = next.Title;
                _eventSoon = soon;
                changed |= SetText(_event, $"{next.Start:HH:mm} {next.Title}");
                var eventBrush = soon ? Ui.Orange : Ui.Muted;
                if (!ReferenceEquals(_event.Foreground, eventBrush))
                    _event.Foreground = eventBrush;
            }

            changed |= SetMargin(_event, _time.Visibility == Visibility.Visible ? 9 : 0);
        }

        var report = _services.Weather;
        var showWeather = options.PillShowWeather && !focus && report is not null;
        changed |= SetVisibility(_weather, showWeather ? Visibility.Visible : Visibility.Collapsed);
        if (showWeather && report is not null)
        {
            changed |= SetMargin(_weather, _time.Visibility == Visibility.Visible || _event.Visibility == Visibility.Visible ? 9 : 0);
            if (report.Code != _weatherCode || report.Temperature != _weatherTemperature || report.IsDay != _weatherDay)
            {
                _weatherCode = report.Code;
                _weatherTemperature = report.Temperature;
                _weatherDay = report.IsDay;
                _weatherIcon.Set(WeatherReport.Icon(report.Code), report.IsDay);
                changed |= SetText(_temperature, WeatherReport.Sign(report.Temperature) + "°");
            }
        }

        var showStats = options.PillShowStats && !focus;
        changed |= SetVisibility(_stats, showStats ? Visibility.Visible : Visibility.Collapsed);
        if (showStats)
        {
            var stats = _services.Stats;
            if (stats.Cpu != _statsCpu || stats.Ram != _statsRam)
            {
                _statsCpu = stats.Cpu;
                _statsRam = stats.Ram;
                changed |= SetText(_stats, $"ЦП {stats.Cpu}%  ·  ОЗУ {stats.Ram}%");
                var statsBrush = stats.Cpu >= 90 || stats.Ram >= 92 ? Ui.Orange : Ui.Muted;
                if (!ReferenceEquals(_stats.Foreground, statsBrush))
                    _stats.Foreground = statsBrush;
            }

            var preceding = _time.Visibility == Visibility.Visible || _event.Visibility == Visibility.Visible || _weather.Visibility == Visibility.Visible;
            changed |= SetMargin(_stats, preceding ? 10 : 0);
        }

        return changed;
    }

    /// <summary>Событие для пилюли — первое не музыкальное, без LINQ и замыкания.</summary>
    private ActivityModel? PrimaryActivity()
    {
        var active = _services.Hub.Active;
        for (var i = 0; i < active.Count; i++)
        {
            if (active[i].Kind != ActivityKind.Music)
                return active[i];
        }

        return null;
    }

    /// <summary>Левый отступ, если он изменился.</summary>
    private static bool SetMargin(FrameworkElement element, double left)
    {
        if (element.Margin.Left == left)
            return false;

        element.Margin = new Thickness(left, 0, 0, 0);
        return true;
    }

    private bool FillActivity(ActivityModel activity)
    {
        var changed = false;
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

        changed |= SetVisibility(_recordDot, recording ? Visibility.Visible : Visibility.Collapsed);
        changed |= SetVisibility(_activityIcon, recording ? Visibility.Collapsed : Visibility.Visible);
        var (glyph, brush) = activity.Kind switch
        {
            ActivityKind.Timer or ActivityKind.Reminder => (Icons.Timer, (Brush)Ui.Orange),
            ActivityKind.Download => (Icons.Download, Ui.Accent),
            ActivityKind.Update => (Icons.Update, Ui.Accent),
            ActivityKind.Pomodoro => (Icons.Focus, Ui.Danger),
            ActivityKind.Break => (Icons.Focus, Ui.Green),
            ActivityKind.Stopwatch => (Icons.Clock, Ui.Accent),
            _ => (Icons.Info, Ui.Text)
        };
        changed |= SetText(_activityIcon, glyph);
        if (!ReferenceEquals(_activityIcon.Foreground, brush))
            _activityIcon.Foreground = brush;

        changed |= SetText(_activityTitle, activity.Title);
        var subtitle = activity.Subtitle ?? "";
        changed |= SetText(_activityValue, subtitle);
        changed |= SetVisibility(_activityValue, subtitle.Length == 0 ? Visibility.Collapsed : Visibility.Visible);
        return changed;
    }

    private bool FillToast(ToastInfo toast)
    {
        var changed = false;
        changed |= SetText(_toastText, toast.Text.ReplaceLineEndings(" "));
        changed |= SetVisibility(_levelTrack, toast.Level is null ? Visibility.Collapsed : Visibility.Visible);
        if (toast.Level is { } level)
        {
            _levelFill.Width = LevelWidth * Math.Clamp(level, 0, 1);
            _levelFill.Background = Ui.Accent;
        }

        if (toast.Swatch is { } color)
        {
            changed |= SetVisibility(_toastSwatch, Visibility.Visible);
            changed |= SetVisibility(_toastIcon, Visibility.Collapsed);
            if (_lastSwatch != color)
            {
                _lastSwatch = color;
                var swatchBrush = new SolidColorBrush(color);
                swatchBrush.Freeze();
                _toastSwatch.Background = swatchBrush;
            }
            return changed;
        }

        changed |= SetVisibility(_toastSwatch, Visibility.Collapsed);
        changed |= SetVisibility(_toastIcon, Visibility.Visible);
        changed |= SetText(_toastIcon, toast.Glyph);
        var iconBrush = toast.Kind switch
        {
            "ok" => Ui.Green,
            "warn" => Ui.Orange,
            "error" => Ui.Danger,
            _ => Ui.Accent
        };
        if (!ReferenceEquals(_toastIcon.Foreground, iconBrush))
            _toastIcon.Foreground = iconBrush;
        return changed;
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

    private static bool SetText(TextBlock block, string value)
    {
        if (block.Text == value)
            return false;
        block.Text = value;
        return true;
    }

    private static bool SetVisibility(UIElement element, Visibility value)
    {
        if (element.Visibility == value)
            return false;
        element.Visibility = value;
        return true;
    }

    private static T Freeze<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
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
