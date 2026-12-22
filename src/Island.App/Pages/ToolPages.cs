using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Island.App.Controls;
using Island.App.Host;
using Island.App.Overlay;
using Island.Core.Commands;
using Island.Core.Focus;
using Island.Platform.Capture;
using Island.Platform.Network;
using Island.Platform.Personalization;
using Island.Platform.Storage;
using Island.Platform.Weather;

namespace Island.App.Pages;

/// <summary>Заметки с простым оформлением. Сохраняются сами, пока вы печатаете.</summary>
internal sealed class NotesPage : PageBase
{
    private readonly StackPanel _list = new();
    private readonly TextBox _title = Ui.Box("Заголовок");
    private readonly RichTextBox _body = new()
    {
        Background = Ui.Chip,
        Foreground = Ui.Text,
        CaretBrush = Ui.Text,
        BorderThickness = new Thickness(0),
        Padding = new Thickness(8),
        FontSize = 13.5,
        FontFamily = Ui.TextFont,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        AcceptsTab = true
    };
    private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private long? _id;
    private bool _loading;

    public NotesPage(PanelView panel) : base(panel, "notes", 350)
    {
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var side = Ui.Rows("auto", "*");
        side.Margin = new Thickness(0, 0, 12, 0);
        var add = Ui.ChipButton(Icons.Add, "Новая заметка", NewNote);
        add.HorizontalAlignment = HorizontalAlignment.Stretch;
        side.Children.Add(add.At(0, 0));
        var scroll = Ui.Scroll(_list);
        scroll.Margin = new Thickness(0, 8, 0, 0);
        side.Children.Add(scroll.At(1, 0));
        Root.Children.Add(side.At(0, 0));

        var editor = Ui.Rows("auto", "auto", "*");
        IslandInput.Attach(_title, panel.Window);
        IslandInput.Attach(_body, panel.Window);
        _body.Document.PagePadding = new Thickness(0);
        _body.Resources.Add(typeof(Paragraph), new Style(typeof(Paragraph)) { Setters = { new Setter(Block.MarginProperty, new Thickness(0, 0, 0, 4)) } });
        editor.Children.Add(_title.At(0, 0));

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 6) };
        tools.Children.Add(Format("Ж", "Жирный", () => Toggle(TextElement.FontWeightProperty, FontWeights.Bold, FontWeights.Normal), FontWeights.Bold));
        tools.Children.Add(Format("К", "Курсив", () => Toggle(TextElement.FontStyleProperty, FontStyles.Italic, FontStyles.Normal), FontWeights.Normal, FontStyles.Italic));
        tools.Children.Add(Ui.IconButton("", () => EditingCommands.ToggleBullets.Execute(null, _body), "Список", 30, 13));
        tools.Children.Add(Ui.IconButton(Icons.Copy, CopyNote, "Скопировать текст заметки", 30, 13));
        tools.Children.Add(Ui.IconButton(Icons.Delete, DeleteNote, "Удалить заметку", 30, 13));
        editor.Children.Add(tools.At(1, 0));
        editor.Children.Add(new Border { Child = _body, CornerRadius = new CornerRadius(10), ClipToBounds = true, Margin = new Thickness(0, 0, 0, 6) }.At(2, 0));
        Root.Children.Add(editor.At(0, 1));

        _title.TextChanged += (_, _) => Touch();
        _body.TextChanged += (_, _) => Touch();
        _save.Tick += (_, _) => Save();
    }

    protected override void Shown()
    {
        Reload();
        if (_id is null && Services.Notes.List().FirstOrDefault() is { } first)
            Open(first);
    }

    protected override void Hidden() => Save();

    private Button Format(string letter, string tip, Action action, FontWeight weight, FontStyle? style = null)
    {
        var button = Ui.IconButton(letter, action, tip, 30, 14);
        button.FontFamily = Ui.TextFont;
        button.FontWeight = weight;
        if (style is { } italic)
            button.FontStyle = italic;
        return button;
    }

    private void Toggle(DependencyProperty property, object on, object off)
    {
        var current = _body.Selection.GetPropertyValue(property);
        _body.Selection.ApplyPropertyValue(property, Equals(current, on) ? off : on);
        _body.Focus();
    }

    private void Reload()
    {
        _list.Children.Clear();
        foreach (var note in Services.Notes.List())
        {
            var item = new StackPanel();
            item.Children.Add(Ui.Label(note.Title, 12.5, weight: FontWeights.Medium));
            item.Children.Add(Ui.Label(Ui.Ago(note.Updated), 11, Ui.Faint));
            var button = Ui.BareButton(item, () => Open(note), new Thickness(9, 6, 9, 6));
            button.Background = note.Id == _id ? Ui.Chip : Brushes.Transparent;
            _list.Children.Add(button);
        }

        if (_list.Children.Count == 0)
            _list.Children.Add(Ui.Wrapped("Заметок пока нет.", 12, Ui.Faint).Margin(8, 10, 8, 0));
    }

    private void Open(NoteEntry note)
    {
        Save();
        _loading = true;
        _id = note.Id;
        _title.Text = note.Title;
        var range = new TextRange(_body.Document.ContentStart, _body.Document.ContentEnd);
        try
        {
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(note.Body));
            range.Load(stream, DataFormats.Rtf);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            // Заметка без разметки (например, созданная командой) открывается как простой текст.
            range.Text = note.Body;
        }

        range.ApplyPropertyValue(TextElement.ForegroundProperty, Ui.Text);
        _loading = false;
        _save.Stop();
        Reload();
    }

    private void NewNote()
    {
        Save();
        _loading = true;
        _id = null;
        _title.Text = "";
        _body.Document.Blocks.Clear();
        _loading = false;
        Reload();
        Panel.Window.BeginTextInput(_title);
    }

    private void Touch()
    {
        if (_loading)
            return;

        _save.Stop();
        _save.Start();
    }

    private void Save()
    {
        if (!_save.IsEnabled)
            return;

        _save.Stop();
        var range = new TextRange(_body.Document.ContentStart, _body.Document.ContentEnd);
        var plain = range.Text.Trim();
        if (_id is null && plain.Length == 0 && _title.Text.Trim().Length == 0)
            return;

        using var stream = new MemoryStream();
        range.Save(stream, DataFormats.Rtf);
        var title = _title.Text.Trim();
        if (title.Length == 0)
        {
            var first = plain.ReplaceLineEndings("\n").Split('\n')[0];
            title = first.Length > 40 ? first[..40] : first;
        }

        _id = Services.Notes.Save(_id, title, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
        Reload();
    }

    private void CopyNote()
    {
        var text = new TextRange(_body.Document.ContentStart, _body.Document.ContentEnd).Text.Trim();
        if (text.Length == 0)
            return;

        Services.CopyText(text);
        Services.Notify("Заметка скопирована", Icons.Copy);
    }

    private void DeleteNote()
    {
        Save();
        if (_id is not { } id || Services.Notes.Delete(id) is not { } deleted)
            return;

        Services.Notify(new ToastInfo("Заметка удалена · Вернуть", Icons.Undo, "info", 10, () =>
        {
            Services.Notes.Save(null, deleted.Title, deleted.Body);
            Reload();
        }));
        _loading = true;
        _id = null;
        _title.Text = "";
        _body.Document.Blocks.Clear();
        _loading = false;
        Reload();
    }
}

/// <summary>Таймеры и напоминания: быстрые кнопки, свободный ввод («напомни в 18:30 позвонить») и список ближайших.</summary>
internal sealed class TimersPage : PageBase
{
    private readonly TextBox _input = Ui.Box("таймер 10 мин чай  ·  напомни в 18:30 позвонить  ·  напомни завтра в 9 зарядка");
    private readonly StackPanel _list = new();
    private readonly TextBlock _hint = Ui.Label("", 12, Ui.Faint);
    private readonly TextBlock _watch = Ui.Label("0:00", 19, weight: FontWeights.SemiBold);
    private readonly TextBlock _watchNote = Ui.Label("", 11.5, Ui.Faint);

    // Строки списка с отсчётами: пересобираются только когда состав напоминаний изменился.
    private readonly List<(long Id, TextBlock Left)> _rows = [];
    private DateTime _rowsDay = DateTime.MinValue;

    public TimersPage(PanelView panel) : base(panel, "timers", 340)
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var quick = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var minutes in new[] { 1, 5, 10, 15, 30, 60 })
        {
            var button = Ui.ChipButton(Icons.Timer, minutes == 60 ? "1 час" : $"{minutes} мин", () =>
            {
                Services.Reminders.Add(TimeSpan.FromMinutes(minutes), "Таймер");
                Reload();
            });
            button.Margin = new Thickness(0, 0, 6, 0);
            quick.Children.Add(button);
        }

        Root.Children.Add(Header("Таймеры и напоминания").At(0, 0));
        Root.Children.Add(quick.At(1, 0));

        IslandInput.Attach(_input, panel.Window);
        _input.Margin = new Thickness(0, 10, 0, 4);
        _input.TextChanged += (_, _) => Explain();
        _input.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter)
                return;

            args.Handled = true;
            Submit();
        };
        var entry = new StackPanel();
        entry.Children.Add(_input);
        entry.Children.Add(_hint.Margin(4, 0, 0, 6));

        // Секундомер: кнопки постоянные, раз в секунду меняются только подписи.
        _watch.FontFamily = Ui.DisplayFont;
        _watch.MinWidth = 64;
        var watch = Ui.Columns("auto", "auto", "*", "auto", "auto", "auto");
        watch.Margin = new Thickness(0, 0, 0, 8);
        watch.Children.Add(Ui.Icon(Icons.Clock, 15, Ui.Accent).Margin(2, 0, 10, 0).At(0, 0));
        watch.Children.Add(_watch.At(0, 1));
        _watchNote.VerticalAlignment = VerticalAlignment.Center;
        watch.Children.Add(_watchNote.Margin(8, 0, 8, 0).At(0, 2));
        watch.Children.Add(Ui.ChipButton(Icons.Play, "Старт · пауза", () =>
        {
            Services.Stopwatch.Toggle(DateTime.Now);
            ShowStopwatch();
        }).Margin(0, 0, 6, 0).At(0, 3));
        watch.Children.Add(Ui.ChipButton(Icons.Add, "Круг", () =>
        {
            Services.Stopwatch.Lap(DateTime.Now);
            ShowStopwatch();
        }).Margin(0, 0, 6, 0).At(0, 4));
        watch.Children.Add(Ui.ChipButton(Icons.Undo, "Сброс", () =>
        {
            Services.Stopwatch.Reset();
            ShowStopwatch();
        }).At(0, 5));
        entry.Children.Add(watch);
        Root.Children.Add(entry.At(2, 0));
        Root.Children.Add(Ui.Scroll(_list).At(3, 0));

        Services.Ticked += () =>
        {
            if (IsShown)
                Reload();
        };
    }

    protected override void Shown() => Reload();

    private void Explain()
    {
        var parsed = CommandParser.Parse(_input.Text);
        _hint.Text = parsed.Kind switch
        {
            ParsedKind.Timer => $"Enter — таймер на {ReminderStore.Format(parsed.Delay)}: {parsed.Text}",
            ParsedKind.Reminder => $"Enter — напомнить {parsed.Due:d MMMM в HH:mm}: {parsed.Text}",
            ParsedKind.Empty => "",
            _ => "Не понял время. Примеры — в подсказке поля."
        };
    }

    private void Submit()
    {
        var parsed = CommandParser.Parse(_input.Text);
        if (parsed.Kind == ParsedKind.Timer)
            Services.Reminders.Add(parsed.Delay, parsed.Text);
        else if (parsed.Kind == ParsedKind.Reminder)
            Services.Reminders.AddAt(parsed.Due, parsed.Text);
        else
            return;

        _input.Text = "";
        Reload();
    }

    private void ShowStopwatch()
    {
        var watch = Services.Stopwatch;
        var now = DateTime.Now;
        var total = watch.Elapsed(now);
        _watch.Text = LapTimer.Format(total);
        _watch.Foreground = watch.IsRunning ? Ui.Text : Ui.Muted;
        if (watch.Laps.Count > 0)
        {
            var last = watch.Laps[^1] - (watch.Laps.Count > 1 ? watch.Laps[^2] : TimeSpan.Zero);
            _watchNote.Text = $"круг {watch.Laps.Count}: {LapTimer.Format(last)} · идёт {LapTimer.Format(total - watch.Laps[^1])}";
        }
        else
        {
            _watchNote.Text = watch.IsRunning ? "секундомер идёт — отсчёт виден в пилюле" : watch.IsActive ? "пауза" : "секундомер";
        }
    }

    private void Reload()
    {
        ShowStopwatch();

        var now = DateTime.Now;
        var upcoming = Services.Reminders.Upcoming();

        // Состав напоминаний меняется редко, а отсчёт — каждую секунду. Поэтому строки, кнопки
        // и их обработчики пересоздаются только когда список изменился, иначе меняются подписи.
        if (upcoming.Count == _rows.Count && _rowsDay == now.Date && SameIds(upcoming))
        {
            for (var i = 0; i < upcoming.Count; i++)
            {
                var left = ReminderStore.Format(upcoming[i].Due - now);
                if (_rows[i].Left.Text != left)
                    _rows[i].Left.Text = left;
            }

            return;
        }

        _rows.Clear();
        _rowsDay = now.Date;
        _list.Children.Clear();
        foreach (var entry in upcoming)
        {
            var row = Ui.Columns("auto", "*", "auto", "auto");
            row.Children.Add(Ui.Icon(Icons.Bell, 14, Ui.Orange).Margin(2, 0, 10, 0).At(0, 0));
            var text = new StackPanel();
            text.Children.Add(Ui.Label(entry.Text, 13));
            text.Children.Add(Ui.Label(entry.Due.Date == now.Date ? $"сегодня в {entry.Due:HH:mm}" : entry.Due.ToString("d MMMM в HH:mm", CultureInfo.GetCultureInfo("ru-RU")), 11, Ui.Faint));
            row.Children.Add(text.At(0, 1));
            var left = Ui.Label(ReminderStore.Format(entry.Due - now), 14, weight: FontWeights.SemiBold);
            left.FontFamily = Ui.DisplayFont;
            row.Children.Add(left.Margin(10, 0, 8, 0).At(0, 2));
            row.Children.Add(Ui.IconButton(Icons.Close, () =>
            {
                Services.Reminders.Cancel(entry.Id);
                Reload();
            }, "Отменить", 28, 10).At(0, 3));
            _list.Children.Add(new Border { Child = row, Padding = new Thickness(8, 6, 4, 6) });
            _rows.Add((entry.Id, left));
        }

        if (_list.Children.Count == 0)
            _list.Children.Add(Empty("Ничего не запланировано."));
    }

    private bool SameIds(IReadOnlyList<ReminderEntry> upcoming)
    {
        for (var i = 0; i < upcoming.Count; i++)
        {
            if (upcoming[i].Id != _rows[i].Id)
                return false;
        }

        return true;
    }
}

/// <summary>Погода: сейчас, ближайшие часы и несколько дней. Данные Open-Meteo.</summary>
internal sealed class WeatherPage : PageBase
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    private readonly WeatherIcon _icon = new(64);
    private readonly TextBlock _temperature = Ui.Label("", 44, weight: FontWeights.SemiBold);
    private readonly TextBlock _summary = Ui.Label("", 14, Ui.Muted);
    private readonly TextBlock _details = Ui.Label("", 12, Ui.Faint);
    private readonly TextBox _place = Ui.Box("Город");
    private readonly StackPanel _hours = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _days = new();

    public WeatherPage(PanelView panel) : base(panel, "weather", 300)
    {
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _temperature.FontFamily = Ui.DisplayFont;
        var now = new StackPanel { Orientation = Orientation.Horizontal };
        now.Children.Add(_icon);
        var text = new StackPanel { Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(_temperature);
        text.Children.Add(_summary);
        text.Children.Add(_details.Margin(0, 3, 0, 0));
        now.Children.Add(text);
        Root.Children.Add(now.At(0, 0));

        var city = Ui.Columns("*", "auto");
        city.VerticalAlignment = VerticalAlignment.Top;
        IslandInput.Attach(_place, panel.Window);
        _place.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter)
                return;

            args.Handled = true;
            _ = ChangePlaceAsync();
        };
        city.Children.Add(_place.At(0, 0));
        city.Children.Add(Ui.IconButton(Icons.Refresh, () => _ = ChangePlaceAsync(), "Обновить", 32, 13).Margin(4, 0, 0, 0).At(0, 1));
        Root.Children.Add(city.At(0, 1));

        var hours = new ScrollViewer { Content = _hours, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 18, 14, 0), VerticalAlignment = VerticalAlignment.Top, Focusable = false };
        Root.Children.Add(hours.At(1, 0));
        _days.Margin = new Thickness(0, 14, 0, 0);
        Root.Children.Add(_days.At(1, 1));

        Services.WeatherChanged += () =>
        {
            if (IsShown)
                Render();
        };
    }

    protected override void Shown()
    {
        _place.Text = Services.Settings.Current.WeatherPlace;
        Render();
        if (Services.Weather is null || DateTime.Now - Services.Weather.Fetched > TimeSpan.FromMinutes(15))
            _ = Services.RefreshWeatherAsync();
    }

    private async Task ChangePlaceAsync()
    {
        var place = _place.Text.Trim();
        if (place != Services.Settings.Current.WeatherPlace)
        {
            Services.Settings.Current.WeatherPlace = place;
            Services.Settings.Save();
        }

        var before = Services.Weather;
        await Services.RefreshWeatherAsync();
        if (ReferenceEquals(before, Services.Weather) && place.Length > 0)
            Services.Notify("Город не найден или нет сети", Icons.Warning, "warn");
    }

    private void Render()
    {
        var report = Services.Weather;
        _hours.Children.Clear();
        _days.Children.Clear();
        if (report is null)
        {
            _icon.Set("cloudy", true);
            _temperature.Text = "—";
            _summary.Text = string.IsNullOrWhiteSpace(Services.Settings.Current.WeatherPlace) ? "Укажите город справа" : "Загружаю прогноз…";
            _details.Text = "";
            return;
        }

        var unit = Services.Settings.Current.WeatherFahrenheit ? "°F" : "°";
        _icon.Set(WeatherReport.Icon(report.Code), report.IsDay);
        _temperature.Text = WeatherReport.Sign(report.Temperature) + unit;
        _summary.Text = $"{report.Place} · {WeatherReport.Describe(report.Code)}";
        _details.Text = $"Ощущается как {WeatherReport.Sign(report.FeelsLike)}°  ·  ветер {report.WindSpeed:0} м/с  ·  влажность {report.Humidity}%";

        foreach (var hour in report.Hours)
        {
            var cell = new StackPanel { Width = 44, Margin = new Thickness(0, 0, 4, 0) };
            cell.Children.Add(Centered(Ui.Label(hour.Time.ToString("HH"), 11.5, Ui.Faint)));
            var icon = new WeatherIcon(22) { Margin = new Thickness(0, 6, 0, 6), HorizontalAlignment = HorizontalAlignment.Center };
            icon.Set(WeatherReport.Icon(hour.Code), hour.IsDay);
            cell.Children.Add(icon);
            cell.Children.Add(Centered(Ui.Label(WeatherReport.Sign(hour.Temperature) + "°", 12.5, weight: FontWeights.Medium)));
            _hours.Children.Add(cell);
        }

        foreach (var day in report.Days.Take(5))
        {
            var row = Ui.Columns("74", "30", "*");
            row.Margin = new Thickness(0, 0, 0, 7);
            var name = day.Date.Date == DateTime.Today ? "Сегодня" : Russian.TextInfo.ToTitleCase(day.Date.ToString("ddd, d", Russian));
            row.Children.Add(Ui.Label(name, 12.5, Ui.Muted).At(0, 0));
            var icon = new WeatherIcon(20) { HorizontalAlignment = HorizontalAlignment.Left };
            icon.Set(WeatherReport.Icon(day.Code), true);
            row.Children.Add(icon.At(0, 1));
            var range = Ui.Label($"{WeatherReport.Sign(day.Min)}° … {WeatherReport.Sign(day.Max)}°", 12.5);
            range.HorizontalAlignment = HorizontalAlignment.Right;
            row.Children.Add(range.At(0, 2));
            _days.Children.Add(row);
        }
    }

    private static TextBlock Centered(TextBlock label)
    {
        label.HorizontalAlignment = HorizontalAlignment.Center;
        return label;
    }
}

/// <summary>Центр управления: Wi-Fi, Bluetooth, VPN, тёмная тема Windows и громкость.</summary>
internal sealed class ControlPage : PageBase
{
    private readonly Tile _wifi;
    private readonly Tile _bluetooth;
    private readonly Tile _vpn;
    private readonly Tile _theme;
    private readonly Tile _focus;
    private readonly Slider _volume = new() { Style = Ui.Style("IslandSlider"), Minimum = 0, Maximum = 1 };
    private readonly Slider _brightness = new() { Style = Ui.Style("IslandSlider"), Minimum = 0, Maximum = 100 };
    private readonly Grid _brightnessRow = Ui.Columns("auto", "*", "auto");
    private readonly DispatcherTimer _brightnessApply = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly Button _mute;
    private readonly WrapPanel _outputs = new();
    private readonly WrapPanel _devices = new();
    private readonly TextBlock _agents = Ui.Wrapped("", 11.5, Ui.Faint);
    private bool _updating;

    public ControlPage(PanelView panel) : base(panel, "control", 388)
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _wifi = new Tile(Icons.Wifi, "Wi-Fi", () => _ = ToggleWifiAsync(), () => IslandActions.OpenExternal("ms-settings:network-wifi"));
        _bluetooth = new Tile(Icons.Bluetooth, "Bluetooth", () => _ = ToggleBluetoothAsync(), () => IslandActions.OpenExternal("ms-settings:bluetooth"));
        _vpn = new Tile(Icons.Vpn, "VPN", ToggleVpn, () => IslandActions.OpenExternal("ms-settings:network-vpn"));
        _theme = new Tile(Icons.Moon, "Тёмная тема", ToggleTheme, () => IslandActions.OpenExternal("ms-settings:colors"));

        _focus = new Tile(Icons.Bell, "Тишина", Panel.Actions.ToggleFocus, () => IslandActions.OpenExternal("ms-settings:quiethours"));

        var tiles = new UniformGrid { Columns = 5 };
        foreach (var tile in new[] { _wifi, _bluetooth, _vpn, _theme, _focus })
            tiles.Children.Add(tile.View);
        Root.Children.Add(tiles.At(0, 0));

        var sound = Ui.Columns("auto", "*", "auto", "auto");
        sound.Margin = new Thickness(4, 16, 4, 4);
        _mute = Ui.IconButton(Icons.Volume, () =>
        {
            Services.Volume.SetMute(!Services.Volume.GetMute());
            _ = RefreshAsync();
        }, "Звук", 32, 15);
        sound.Children.Add(_mute.At(0, 0));
        sound.Children.Add(_volume.Margin(8, 0, 12, 0).At(0, 1));
        var percent = Ui.Label("", 12.5, Ui.Muted);
        percent.MinWidth = 38;
        percent.TextAlignment = TextAlignment.Right;
        sound.Children.Add(percent.At(0, 2));
        sound.Children.Add(Ui.IconButton(Icons.Mixer, () => Panel.Navigate("mixer"), "Громкость каждой программы", 30, 14).Margin(6, 0, 0, 0).At(0, 3));
        _volume.ValueChanged += (_, args) =>
        {
            percent.Text = $"{args.NewValue:0%}";
            if (!_updating)
                Services.Volume.SetScalar((float)args.NewValue);
        };
        Root.Children.Add(sound.At(1, 0));

        // Яркость: строка видна, только если экраном можно управлять.
        _brightnessRow.Margin = new Thickness(4, 6, 4, 4);
        _brightnessRow.Visibility = Visibility.Collapsed;
        var sun = Ui.Icon(Icons.Brightness, 15);
        sun.Width = 32;
        _brightnessRow.Children.Add(sun.At(0, 0));
        _brightnessRow.Children.Add(_brightness.Margin(8, 0, 12, 0).At(0, 1));
        var brightnessPercent = Ui.Label("", 12.5, Ui.Muted);
        brightnessPercent.MinWidth = 38;
        brightnessPercent.TextAlignment = TextAlignment.Right;
        _brightnessRow.Children.Add(brightnessPercent.At(0, 2));
        _brightness.ValueChanged += (_, args) =>
        {
            brightnessPercent.Text = $"{args.NewValue:0}%";
            if (_updating)
                return;

            // Монитор отвечает медленно: применяем не каждое движение ползунка, а с короткой паузой.
            _brightnessApply.Stop();
            _brightnessApply.Start();
        };
        _brightnessApply.Tick += (_, _) =>
        {
            _brightnessApply.Stop();
            var value = (int)Math.Round(_brightness.Value);
            Task.Run(() => Platform.Display.Brightness.Set(value));
        };
        Root.Children.Add(_brightnessRow.At(2, 0));

        var bottom = new StackPanel { Margin = new Thickness(4, 10, 4, 0) };
        bottom.Children.Add(Ui.Label("Вывод звука", 12, Ui.Faint));
        bottom.Children.Add(_outputs.Margin(0, 6, 0, 6));
        bottom.Children.Add(Ui.Label("Устройства Bluetooth", 12, Ui.Faint));
        bottom.Children.Add(_devices.Margin(0, 6, 0, 0));
        bottom.Children.Add(_agents.Margin(0, 10, 0, 0));
        Root.Children.Add(Ui.Scroll(bottom).At(3, 0));
    }

    protected override void Shown() => _ = RefreshAsync();

    public override void ApplySettings()
    {
        var focus = Services.Settings.Current.FocusMode;
        _focus.Set(focus, focus ? "Только важное" : "Выключена");
    }

    private async Task RefreshOutputsAsync()
    {
        var outputs = await Task.Run(Platform.Audio.AudioDevices.Outputs);
        _outputs.Children.Clear();
        foreach (var output in outputs)
        {
            var chip = Ui.ChipButton(Icons.Speaker, output.Name, () =>
            {
                Panel.Actions.SetAudioDevice(output);
                _ = RefreshAsync();
            }, output.IsDefault ? "Звук идёт сюда" : "Переключить звук на это устройство");
            chip.Tag = output.IsDefault ? "on" : null;
            chip.Margin = new Thickness(0, 0, 6, 6);
            chip.MaxWidth = 300;
            _outputs.Children.Add(chip);
        }

        if (outputs.Count == 0)
            _outputs.Children.Add(Ui.Label("Устройств вывода нет", 12, Ui.Faint));
    }

    private async Task RefreshAsync()
    {
        _updating = true;
        _volume.IsEnabled = Services.Volume.Available;
        _volume.Value = Services.Volume.GetScalar();
        var muted = Services.Volume.GetMute();
        _mute.Content = muted ? Icons.Mute : Icons.Volume;
        _mute.Foreground = muted ? Ui.Danger : Ui.Text;
        _updating = false;

        _theme.Set(ThemeSwitch.IsDark(), ThemeSwitch.IsDark() ? "Включена" : "Выключена");
        ApplySettings();
        await RefreshOutputsAsync();

        var brightness = await Task.Run(Platform.Display.Brightness.Get);
        _brightnessRow.Visibility = brightness is null ? Visibility.Collapsed : Visibility.Visible;
        if (brightness is { } level)
        {
            _updating = true;
            _brightness.Value = level;
            _updating = false;
        }

        var wifi = await Task.Run(WifiRadio.Status);
        _wifi.Set(wifi.IsOn, !wifi.HasAdapter ? "Нет адаптера" : !wifi.IsOn ? "Выключен" : wifi.Network is { Length: > 0 } ? $"{wifi.Network} · {wifi.Signal}%" : "Не подключён");
        _wifi.Enabled = wifi.HasAdapter;

        Services.Vpn.Poll();
        var profiles = VpnWatch.Profiles();
        _vpn.Set(Services.Vpn.IsConnected, Services.Vpn.IsConnected ? Services.Vpn.ConnectionName ?? "Подключён" : profiles.Count == 0 ? "Нет профилей" : profiles[0]);

        var on = await BluetoothCenter.IsOnAsync();
        var devices = on == true ? await BluetoothCenter.DevicesAsync() : [];
        var connected = devices.Count(device => device.Connected);
        _bluetooth.Set(on == true, on is null ? "Нет модуля" : on == false ? "Выключен" : connected > 0 ? $"Подключено: {connected}" : "Включён");
        _bluetooth.Enabled = on is not null;

        _devices.Children.Clear();
        foreach (var device in devices.Take(8))
        {
            var chip = new StackPanel { Orientation = Orientation.Horizontal };
            chip.Children.Add(new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Fill = device.Connected ? Ui.Green : Ui.Faint, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
            chip.Children.Add(Ui.Label(device.Name, 12, device.Connected ? Ui.Text : Ui.Muted));
            _devices.Children.Add(new Border { Child = chip, Background = Ui.Chip, CornerRadius = new CornerRadius(9), Padding = new Thickness(9, 5, 10, 5), Margin = new Thickness(0, 0, 6, 6) });
        }

        if (devices.Count == 0)
            _devices.Children.Add(Ui.Label(on == true ? "Сопряжённых устройств нет" : "Bluetooth выключен", 12, Ui.Faint));

        var agents = Services.Agents.Describe();
        _agents.Text = agents.StartsWith("Claude Code и Codex не", StringComparison.Ordinal) ? "" : "Агенты: " + agents.ReplaceLineEndings(" · ");
    }

    private async Task ToggleWifiAsync()
    {
        var status = await Task.Run(WifiRadio.Status);
        if (!status.HasAdapter)
            return;

        var ok = await Task.Run(() => WifiRadio.Set(!status.IsOn));
        if (!ok)
            Services.Notify("Windows не дала переключить Wi-Fi", Icons.Warning, "warn");
        await Task.Delay(700);
        await RefreshAsync();
    }

    private async Task ToggleBluetoothAsync()
    {
        var on = await BluetoothCenter.IsOnAsync();
        if (on is null)
            return;

        if (!await BluetoothCenter.SetAsync(!on.Value))
            Services.Notify("Windows не дала переключить Bluetooth", Icons.Warning, "warn");
        await Task.Delay(500);
        await RefreshAsync();
    }

    private void ToggleVpn()
    {
        if (Services.Vpn.IsConnected && Services.Vpn.ConnectionName is { } active && VpnWatch.Profiles().Contains(active))
        {
            VpnWatch.Disconnect(active);
            Services.Notify("VPN отключается", Icons.Vpn, "info");
        }
        else if (VpnWatch.Profiles().FirstOrDefault() is { } profile)
        {
            VpnWatch.Connect(profile);
            Services.Notify("Подключаю " + profile, Icons.Vpn, "info");
        }
        else
        {
            IslandActions.OpenExternal("ms-settings:network-vpn");
            return;
        }

        _ = RefreshLaterAsync();
    }

    private void ToggleTheme()
    {
        ThemeSwitch.SetDark(!ThemeSwitch.IsDark());
        _ = RefreshAsync();
    }

    private async Task RefreshLaterAsync()
    {
        await Task.Delay(2500);
        await RefreshAsync();
    }

    /// <summary>Плитка-переключатель: значок, название, состояние. Правая кнопка мыши открывает параметры Windows.</summary>
    private sealed class Tile
    {
        private readonly Border _plate = new() { Width = 38, Height = 38, CornerRadius = new CornerRadius(19) };
        private readonly TextBlock _icon;
        private readonly TextBlock _state = Ui.Label("", 11.5, Ui.Faint);
        private readonly Button _button;

        public Tile(string glyph, string title, Action toggle, Action settings)
        {
            _icon = Ui.Icon(glyph, 16);
            _plate.Child = _icon;
            var text = new StackPanel { Margin = new Thickness(11, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(Ui.Label(title, 13, weight: FontWeights.Medium));
            text.Children.Add(_state);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(_plate);
            row.Children.Add(text);
            _button = Ui.BareButton(row, toggle, new Thickness(12, 12, 8, 12));
            _button.Background = Ui.Chip;
            _button.Margin = new Thickness(0, 0, 8, 0);
            _button.ToolTip = "Правая кнопка — параметры Windows";
            _button.MouseRightButtonUp += (_, _) => settings();
            Set(false, "…");
        }

        public UIElement View => _button;

        public bool Enabled
        {
            set => _button.IsEnabled = value;
        }

        public void Set(bool on, string state)
        {
            _plate.Background = on ? Ui.Accent : Ui.ChipHover;
            _icon.Foreground = on ? Brushes.White : Ui.Muted;
            _state.Text = state;
        }
    }
}

/// <summary>Выбор персонажа, который живёт в пилюле и в шапке панели.</summary>
internal sealed class HeroesPage : PageBase
{
    private readonly List<(CharacterView View, Border Frame, string Id)> _cells = [];

    public HeroesPage(PanelView panel) : base(panel, "heroes", 236)
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Root.Children.Add(Header("Персонаж", Ui.Label("Следит за курсором и танцует под музыку", 12, Ui.Faint)).At(0, 0));

        var grid = new UniformGrid { Columns = CharacterView.Characters.Length, VerticalAlignment = VerticalAlignment.Top };
        foreach (var (id, name) in CharacterView.Characters)
        {
            var view = new CharacterView { Width = 60, Height = 60, CharacterId = id == "none" ? "eyes" : id, Opacity = id == "none" ? 0.18 : 1 };
            var column = new StackPanel();
            column.Children.Add(new Border { Height = 84, Child = view });
            var caption = Ui.Label(name, 12, Ui.Muted);
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            caption.TextWrapping = TextWrapping.Wrap;
            caption.TextAlignment = TextAlignment.Center;
            column.Children.Add(caption);

            var button = Ui.BareButton(column, () => Pick(id), new Thickness(4, 10, 4, 12));
            var frame = new Border { Child = button, CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(2), BorderBrush = Brushes.Transparent, Margin = new Thickness(3) };
            grid.Children.Add(frame);
            _cells.Add((view, frame, id));
        }

        Root.Children.Add(grid.At(1, 0));
        Mark();
    }

    public override void Tick(double level, bool playing, double dt)
    {
        // Источник представления у страницы и её ячеек один и тот же: спрашиваем один раз,
        // а не восемь. Смещение курсора до ячейки считаем одним переводом точки.
        if (PresentationSource.FromVisual(Root) is null)
            return;

        var cursor = Mouse.GetPosition(Root);
        var rootOrigin = Root.TranslatePoint(new Point(0, 0), Root);
        foreach (var (view, _, _) in _cells)
        {
            if (view.TranslatePoint(new Point(0, 0), Root) is { } offset)
                view.Tick(new Point(cursor.X - rootOrigin.X - offset.X, cursor.Y - rootOrigin.Y - offset.Y), playing ? level : 0, dt);
        }
    }

    public override void ApplySettings() => Mark();

    private void Pick(string id)
    {
        Services.Settings.Current.CharacterId = id;
        Services.Settings.Save();
        Mark();
    }

    private void Mark()
    {
        foreach (var (_, frame, id) in _cells)
            frame.BorderBrush = id == Services.Settings.Current.CharacterId ? Ui.Accent : Brushes.Transparent;
    }
}

/// <summary>QR-коды: слева код из любого текста, справа — то, что прочитано с экрана.</summary>
internal sealed class QrPage : PageBase
{
    private readonly QrView _code = new() { Width = 172, Height = 172 };
    private readonly TextBox _text = Ui.Box("Текст или ссылка для QR-кода");
    private readonly StackPanel _results = new();

    public QrPage(PanelView panel) : base(panel, "qr", 276)
    {
        Latest = this;
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var left = new StackPanel();
        left.Children.Add(_code);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(Ui.ChipButton(Icons.Copy, "Копировать", CopyCode));
        var save = Ui.ChipButton(Icons.Save, "", SaveCode, "Сохранить PNG");
        save.Margin = new Thickness(6, 0, 0, 0);
        buttons.Children.Add(save);
        left.Children.Add(buttons);
        Root.Children.Add(left.At(0, 0));

        var right = Ui.Rows("auto", "auto", "*");
        right.Margin = new Thickness(14, 0, 0, 0);
        IslandInput.Attach(_text, panel.Window);
        _text.AcceptsReturn = false;
        _text.TextChanged += (_, _) => _code.Set(QrTools.Encode(_text.Text.Trim()));
        right.Children.Add(_text.At(0, 0));

        var scan = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 8) };
        var whole = Ui.ChipButton(Icons.FullScreen, "Найти на экране", () => panel.Actions.Run("qr"));
        whole.Margin = new Thickness(0, 0, 6, 0);
        scan.Children.Add(whole);
        var area = Ui.ChipButton(Icons.Crop, "Выделить область", panel.Actions.ScanQrRegion);
        area.Margin = new Thickness(0, 0, 6, 0);
        scan.Children.Add(area);
        scan.Children.Add(Ui.ChipButton(Icons.Paste, "Из буфера", FromClipboard));
        right.Children.Add(scan.At(1, 0));
        right.Children.Add(Ui.Scroll(_results).At(2, 0));
        Root.Children.Add(right.At(0, 1));

        ShowResults([]);
    }

    /// <summary>Последняя созданная страница — в неё действия отправляют найденные коды.</summary>
    public static QrPage? Latest { get; private set; }

    protected override void Shown()
    {
        if (_text.Text.Length == 0)
            FromClipboard();
    }

    public void ShowResults(IReadOnlyList<string> codes)
    {
        _results.Children.Clear();
        if (codes.Count == 0)
        {
            _results.Children.Add(Ui.Wrapped("Найденные на экране коды появятся здесь.", 12.5, Ui.Faint).Margin(2, 6, 0, 0));
            return;
        }

        foreach (var code in codes)
        {
            var row = Ui.Columns("*", "auto", "auto");
            var label = Ui.Wrapped(code.Length > 300 ? code[..300] + "…" : code, 12.5);
            label.MaxHeight = 54;
            row.Children.Add(label.At(0, 0));
            row.Children.Add(Ui.IconButton(Icons.Copy, () =>
            {
                Services.CopyText(code);
                Services.Notify("Скопировано", Icons.Copy);
            }, "Копировать", 28, 12).At(0, 1));
            if (Uri.TryCreate(code, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                row.Children.Add(Ui.IconButton(Icons.OpenExternal, () => IslandActions.OpenExternal(uri.AbsoluteUri), "Открыть ссылку", 28, 12).At(0, 2));
            _results.Children.Add(Ui.Card(row, 10, new Thickness(10, 6, 4, 6)).Margin(0, 0, 0, 6));
        }
    }

    private void FromClipboard()
    {
        try
        {
            if (Clipboard.ContainsText())
                _text.Text = Clipboard.GetText().Trim() is { Length: <= 1200 } text ? text : "";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
        }
    }

    private BitmapSource? RenderCode()
    {
        if (!_code.HasCode)
            return null;

        var bitmap = new RenderTargetBitmap(688, 688, 384, 384, PixelFormats.Pbgra32);
        bitmap.Render(_code);
        bitmap.Freeze();
        return bitmap;
    }

    private void CopyCode()
    {
        if (RenderCode() is not { } bitmap)
            return;

        Services.CopyImage(bitmap);
        Services.Notify("QR-код в буфере", Icons.Qr);
    }

    private void SaveCode()
    {
        if (RenderCode() is not { } bitmap)
            return;

        var path = ScreenCapture.NewFileName(Services.CaptureFolder, "QR", "png");
        File.WriteAllBytes(path, Ui.EncodePng(bitmap));
        Services.Notify(new ToastInfo("QR-код сохранён — нажмите, чтобы показать файл", Icons.Save, "ok", 4, () => IslandActions.Reveal(path)));
    }
}
