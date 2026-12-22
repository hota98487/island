using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Island.App.Controls;
using Island.App.Overlay;
using Island.Platform.Audio;
using Island.Platform.Shell;

namespace Island.App.Pages;

/// <summary>
/// Микшер: общий звук, устройство вывода и громкость каждой программы отдельно —
/// браузер, Discord, игра. Список обновляется раз в пару секунд, пока страница открыта.
/// </summary>
internal sealed class MixerPage : PageBase
{
    private const double RowHeight = 42;

    private static readonly Dictionary<string, ImageSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Сбрасывает кэш значков: при следующем показе они загрузятся заново.</summary>
    internal static void ReleaseIcons() => IconCache.Clear();

    private readonly Slider _master = new() { Style = Ui.Style("IslandSlider"), Minimum = 0, Maximum = 1 };
    private readonly TextBlock _masterPercent = Ui.Label("", 12.5, Ui.Muted);
    private readonly Button _masterMute;
    private readonly WrapPanel _outputs = new();
    private readonly StackPanel _list = new();
    private readonly Dictionary<string, AppRow> _rows = [];
    private readonly Dictionary<string, (IReadOnlyList<uint> Pids, float Volume)> _pending = [];
    private bool _flushing;
    private bool _updating;
    private bool _loading;
    private int _ticks;
    private int _appsCount = 1;
    private string? _loggedDevicesError;

    public MixerPage(PanelView panel) : base(panel, "mixer", 300)
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Root.Children.Add(Header("Громкость приложений", Ui.IconButton(Icons.Refresh, () =>
        {
            _ = RefreshAsync();
            _ = RefreshOutputsAsync();
        }, "Обновить", 30, 13)).At(0, 0));

        var master = Ui.Columns("34", "*", "auto");
        master.Margin = new Thickness(0, 0, 0, 6);
        _masterMute = Ui.IconButton(Icons.Volume, () =>
        {
            Services.Volume.SetMute(!Services.Volume.GetMute());
            RefreshMaster();
        }, "Звук системы", 30, 14);
        master.Children.Add(_masterMute.At(0, 0));
        var masterSlider = new StackPanel();
        masterSlider.Children.Add(Ui.Label("Общая громкость", 11.5, Ui.Faint).Margin(8, 0, 0, 0));
        masterSlider.Children.Add(_master.Margin(8, 0, 12, 0));
        master.Children.Add(masterSlider.At(0, 1));
        _masterPercent.MinWidth = 40;
        _masterPercent.TextAlignment = TextAlignment.Right;
        master.Children.Add(_masterPercent.Margin(0, 12, 6, 0).At(0, 2));
        _master.ValueChanged += (_, args) =>
        {
            _masterPercent.Text = $"{args.NewValue:0%}";
            if (_updating)
                return;

            Services.Volume.SetScalar((float)args.NewValue);
            if (args.NewValue > 0.001 && Services.Volume.GetMute())
            {
                Services.Volume.SetMute(false);
                RefreshMaster();
            }
        };
        Root.Children.Add(master.At(1, 0));

        var outputs = new StackPanel { Margin = new Thickness(2, 0, 0, 6) };
        outputs.Children.Add(Ui.Label("Вывод звука", 11.5, Ui.Faint).Margin(0, 0, 0, 5));
        outputs.Children.Add(_outputs);
        Root.Children.Add(outputs.At(2, 0));

        var scroll = Ui.Scroll(_list);
        scroll.Margin = new Thickness(0, 2, 0, 0);
        Root.Children.Add(scroll.At(3, 0));

        Services.Ticked += () =>
        {
            if (IsShown && ++_ticks % 2 == 0)
                _ = RefreshAsync();
        };
    }

    protected override void Shown()
    {
        _ = RefreshAsync();
        _ = RefreshOutputsAsync();
    }

    private void RefreshMaster()
    {
        _updating = true;
        try
        {
            _master.IsEnabled = Services.Volume.Available;
            if (!_master.IsMouseCaptureWithin)
                _master.Value = Services.Volume.GetScalar();
            _masterPercent.Text = $"{_master.Value:0%}";
            var muted = Services.Volume.GetMute();
            _masterMute.Content = muted ? Icons.Mute : Icons.Volume;
            _masterMute.Foreground = muted ? Ui.Danger : Ui.Text;
        }
        finally
        {
            _updating = false;
        }
    }

    private async Task RefreshOutputsAsync()
    {
        var outputs = await Task.Run(AudioDevices.Outputs);
        _outputs.Children.Clear();
        foreach (var output in outputs)
        {
            var chip = Ui.ChipButton(Icons.Speaker, output.Name, () =>
            {
                Panel.Actions.SetAudioDevice(output);
                _ = RefreshOutputsAsync();
                _ = RefreshAsync();
            }, output.IsDefault ? "Звук идёт сюда" : "Переключить звук на это устройство");
            chip.Tag = output.IsDefault ? "on" : null;
            chip.Margin = new Thickness(0, 0, 6, 6);
            chip.MaxWidth = 260;
            _outputs.Children.Add(chip);
        }

        if (outputs.Count == 0)
        {
            if (AudioDevices.LastError is { } error && error != _loggedDevicesError)
            {
                _loggedDevicesError = error;
                App.LogInfo("Аудиоустройства: " + error);
            }

            _outputs.Children.Add(Ui.Label("Не удалось получить устройства вывода — нажмите «Обновить»", 12, Ui.Faint));
        }

        RecalcHeight();
    }

    private async Task RefreshAsync()
    {
        if (_loading)
            return;

        _loading = true;
        try
        {
            RefreshMaster();
            var apps = await Task.Run(AppVolumes.List);
            if (IsShown)
                Render(apps);
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
        finally
        {
            _loading = false;
        }
    }

    private void Render(IReadOnlyList<AppAudio> apps)
    {
        // Состав строк меняется редко, а список обновляется раз в пару секунд: сверяем ключи
        // напрямую, без склейки строки на каждый опрос.
        var sameLayout = apps.Count == _rows.Count;
        if (sameLayout)
        {
            foreach (var app in apps)
            {
                if (!_rows.ContainsKey(app.Key))
                {
                    sameLayout = false;
                    break;
                }
            }
        }

        if (!sameLayout)
        {
            _rows.Clear();
            _list.Children.Clear();
            foreach (var app in apps)
            {
                var row = new AppRow(this, app);
                _rows[app.Key] = row;
                _list.Children.Add(row.View);
            }

            if (apps.Count == 0)
            {
                var note = AppVolumes.LastError is not null
                    ? "Список программ сейчас недоступен — нажмите «Обновить»"
                    : "Сейчас ни одна программа не выводит звук. Включите музыку или видео — программа появится здесь.";
                _list.Children.Add(EmptyState(Icons.Volume, AppVolumes.LastError is not null ? "Звук приложений недоступен" : "Тишина в микшере", note, boxHeight: 110));
            }
        }

        foreach (var app in apps)
        {
            if (_rows.TryGetValue(app.Key, out var row))
                row.Update(app);
        }

        _appsCount = apps.Count;
        RecalcHeight();
    }

    private void RecalcHeight()
    {
        var listHeight = _appsCount == 0 ? 110 + 6 : Math.Min(_appsCount, 9) * RowHeight + 4;
        SetHeight(FitListHeight(3, listHeight + 4, 232, 470));
    }

    /// <summary>
    /// Ползунок шлёт десятки значений в секунду. Пишем в Windows только последнее значение
    /// каждой программы и по одному запросу за раз — так звук не «догоняет» ползунок.
    /// </summary>
    private void QueueVolume(string key, IReadOnlyList<uint> pids, float volume)
    {
        _pending[key] = (pids, volume);
        if (!_flushing)
            _ = FlushAsync();
    }

    private async Task FlushAsync()
    {
        _flushing = true;
        try
        {
            while (_pending.Count > 0)
            {
                var batch = _pending.Values.ToList();
                _pending.Clear();
                await Task.Run(() =>
                {
                    foreach (var (pids, volume) in batch)
                        AppVolumes.SetVolume([.. pids], volume);
                });
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
        finally
        {
            _flushing = false;
        }
    }

    private static async Task LoadIconAsync(string? path, Border host)
    {
        if (path is null)
            return;

        if (!IconCache.TryGetValue(path, out var source))
        {
            var image = await Task.Run(() => ShellThumbnail.Get(path, 32, iconOnly: true));
            source = image is null ? null : Ui.Bitmap(image);
            IconCache[path] = source;
        }

        if (source is null)
            return;

        host.Background = Brushes.Transparent;
        host.Child = new Image { Source = source, Width = 24, Height = 24 };
    }

    /// <summary>Строка программы: значок, имя, ползунок, проценты, выключение звука.</summary>
    private sealed class AppRow
    {
        private readonly MixerPage _page;
        private readonly Slider _slider = new() { Style = Ui.Style("IslandSlider"), Minimum = 0, Maximum = 1 };
        private readonly TextBlock _name = Ui.Label("", 13, weight: FontWeights.Medium);
        private readonly TextBlock _percent = Ui.Label("", 12.5, Ui.Muted);
        private readonly System.Windows.Shapes.Ellipse _live = new() { Width = 6, Height = 6, Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly Button _mute;
        private AppAudio _app;
        private bool _muted;
        private long _touched;
        private bool _setting;

        public AppRow(MixerPage page, AppAudio app)
        {
            _page = page;
            _app = app;
            var grid = Ui.Columns("34", "176", "*", "46", "auto");
            grid.Height = RowHeight;

            var icon = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), Background = Ui.Chip, Child = Ui.Icon(app.ProcessIds.Contains(0u) ? Icons.Bell : Icons.App, 13, Ui.Muted) };
            grid.Children.Add(icon.At(0, 0));
            _ = LoadIconAsync(app.ExePath, icon);

            var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 8, 0) };
            _name.MaxWidth = 150;
            title.Children.Add(_name);
            _live.Fill = Ui.Green;
            title.Children.Add(_live);
            grid.Children.Add(title.At(0, 1));

            _slider.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(_slider.At(0, 2));
            _percent.TextAlignment = TextAlignment.Right;
            grid.Children.Add(_percent.Margin(0, 0, 4, 0).At(0, 3));

            _mute = Ui.IconButton(Icons.Volume, ToggleMute, "Выключить звук программы", 30, 13);
            grid.Children.Add(_mute.Margin(4, 0, 0, 0).At(0, 4));

            _slider.ValueChanged += (_, args) =>
            {
                _percent.Text = $"{args.NewValue:0%}";
                if (_setting)
                    return;

                _touched = Environment.TickCount64;
                _page.QueueVolume(_app.Key, _app.ProcessIds, (float)args.NewValue);
            };

            View = new Border { Child = grid, Padding = new Thickness(2, 0, 2, 0) };
            Update(app);
        }

        public UIElement View { get; }

        public void Update(AppAudio app)
        {
            _app = app;
            // Список обновляется раз в пару секунд, а строки обычно не меняются: пишем только
            // то, что действительно изменилось, чтобы не гонять компоновку впустую.
            if (_name.Text != app.Name)
                _name.Text = app.Name;
            var tip = app.ExePath ?? app.Name;
            if (_name.ToolTip as string != tip)
                _name.ToolTip = tip;

            var nameBrush = app.Playing ? Ui.Text : Ui.Muted;
            if (!ReferenceEquals(_name.Foreground, nameBrush))
                _name.Foreground = nameBrush;

            var live = app.Playing ? Visibility.Visible : Visibility.Collapsed;
            if (_live.Visibility != live)
                _live.Visibility = live;

            // Только что двигали ползунок — не перебиваем его старым значением из Windows.
            var fresh = Environment.TickCount64 - _touched < 2500;
            if (!_slider.IsMouseCaptureWithin && !fresh)
            {
                _setting = true;
                _slider.Value = app.Volume;
                _setting = false;
            }

            var percent = $"{_slider.Value:0%}";
            if (_percent.Text != percent)
                _percent.Text = percent;
            if (!fresh)
                _muted = app.Muted;
            ShowMute();
        }

        private void ToggleMute()
        {
            _muted = !_muted;
            _touched = Environment.TickCount64;
            ShowMute();
            var pids = _app.ProcessIds.ToArray();
            var mute = _muted;
            _ = Task.Run(() => AppVolumes.SetMute(pids, mute));
        }

        private void ShowMute()
        {
            var glyph = _muted ? Icons.Mute : Icons.Volume;
            if (!ReferenceEquals(_mute.Content, glyph))
            {
                _mute.Content = glyph;
                _mute.Foreground = _muted ? Ui.Danger : Ui.Text;
                _mute.ToolTip = _muted ? "Включить звук программы" : "Выключить звук программы";
                _slider.Opacity = _muted ? 0.45 : 1;
            }
        }
    }
}
