using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Island.App.Controls;
using Island.App.Overlay;
using Island.Core.Motion;
using Island.Core.Settings;
using Island.Platform.Status;
using Island.Platform.Weather;

namespace Island.App.Pages;

/// <summary>
/// Страница «Виджеты»: набор мини-блоков, который пользователь собирает сам. Встроенные блоки —
/// система, температура, погода, часы другого города, батарея, ближайшее событие, курс монеты, заметка.
/// Блок «Свой» показывает значение из любого адреса, который отдаёт JSON.
/// </summary>
internal sealed class WidgetsPage : PageBase
{
    private static readonly (string Type, string Title, string Glyph, string? Prompt)[] Kinds =
    [
        ("system", "Система", Icons.Stats, null),
        ("temp", "Температура", Icons.Stats, null),
        ("weather", "Погода", Icons.Sun, null),
        ("event", "Ближайшее событие", Icons.Calendar, null),
        ("battery", "Батарея", Icons.Battery, null),
        ("clock", "Часы другого города", Icons.Clock, "Часовой пояс: Asia/Tokyo, Europe/London, America/New_York"),
        ("crypto", "Курс монеты", Icons.Star, "Монета, как на CoinGecko: bitcoin, ethereum, toncoin"),
        ("note", "Заметка", Icons.Note, "Текст заметки"),
        ("json", "Свой (JSON)", Icons.Globe, "Название | адрес https://… | путь к значению, например data.price")
    ];

    private readonly WrapPanel _cards = new();
    private readonly Button _add;
    private readonly Grid _entry = Ui.Columns("*", "auto", "auto");
    private readonly TextBox _param = Ui.Box();
    private readonly List<LiveCard> _live = [];
    private string? _pendingType;
    private int _ticks;

    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    public WidgetsPage(PanelView panel) : base(panel, "widgets", 300)
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _add = Ui.ChipButton(Icons.Add, "Добавить", () => { });
        _add.Click += (_, _) => ShowAddMenu();
        _add.HorizontalAlignment = HorizontalAlignment.Right;
        var addBar = new Grid { Margin = new Thickness(2, 0, 0, 8) };
        addBar.Children.Add(_add);
        Root.Children.Add(addBar.At(0, 0));

        IslandInput.Attach(_param, panel.Window);
        _param.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter)
                return;

            args.Handled = true;
            ConfirmAdd();
        };
        var confirm = Ui.ChipButton(Icons.Check, "Добавить", ConfirmAdd);
        confirm.Tag = "on";
        _entry.Children.Add(_param.At(0, 0));
        _entry.Children.Add(confirm.Margin(8, 0, 0, 0).At(0, 1));
        _entry.Children.Add(Ui.IconButton(Icons.Close, CancelAdd, "Отмена", 30, 10).Margin(4, 0, 0, 0).At(0, 2));
        _entry.Margin = new Thickness(0, 0, 0, 8);
        _entry.Visibility = Visibility.Collapsed;
        Root.Children.Add(_entry.At(1, 0));
        _entry.SizeChanged += (_, _) => FitHeight();

        Root.Children.Add(Ui.Scroll(_cards).At(2, 0));

        Services.Ticked += () =>
        {
            if (IsShown)
                Update(force: false);
        };
        Services.WeatherChanged += () =>
        {
            if (IsShown)
                Update(force: false);
        };
    }

    protected override void Shown()
    {
        Services.StatsWatchers++;
        Build();
    }

    protected override void Hidden()
    {
        Services.StatsWatchers = Math.Max(0, Services.StatsWatchers - 1);
        CancelAdd();
    }

    public override void ApplySettings()
    {
        if (IsShown)
            Build();
    }

    // ── Добавление и удаление ────────────────────────────────────────────────

    private void ShowAddMenu()
    {
        var entries = Kinds
            .Select(kind => new MenuEntry(kind.Title, () => BeginAdd(kind.Type), kind.Glyph, Hint: kind.Prompt is null ? null : "…"))
            .ToList();
        Panel.ShowMenu(_add, entries, 240);
    }

    private void BeginAdd(string type)
    {
        var kind = Kinds.First(item => item.Type == type);
        if (kind.Prompt is null)
        {
            Add(type, "");
            return;
        }

        _pendingType = type;
        _param.Text = "";
        _param.Tag = kind.Prompt;
        _entry.Visibility = Visibility.Visible;
        FitHeight();
        Panel.Window.BeginTextInput(_param);
    }

    private void ConfirmAdd()
    {
        if (_pendingType is not { } type || _param.Text.Trim().Length == 0)
            return;

        Add(type, _param.Text.Trim());
        CancelAdd();
    }

    private void CancelAdd()
    {
        if (_pendingType is null && _entry.Visibility != Visibility.Visible)
            return;

        _pendingType = null;
        _entry.Visibility = Visibility.Collapsed;
        FitHeight();
    }

    private void Add(string type, string param)
    {
        var widgets = Services.Settings.Current.Widgets;
        if (widgets.Count >= 12)
        {
            Services.Notify("На странице помещается двенадцать виджетов", Icons.Warning, "warn");
            return;
        }

        widgets.Add(new WidgetSettings { Type = type, Param = param });
        Services.Settings.Save();
    }

    private void Remove(WidgetSettings config)
    {
        Services.Settings.Current.Widgets.Remove(config);
        Services.Settings.Save();
    }

    // ── Отрисовка ────────────────────────────────────────────────────────────

    private void Build()
    {
        _cards.Children.Clear();
        _live.Clear();
        foreach (var config in Services.Settings.Current.Widgets)
        {
            var kind = Kinds.FirstOrDefault(item => item.Type == config.Type);
            if (kind.Type is null)
                continue;

            var title = Ui.Label(TitleOf(config, kind.Title), 11.5, Ui.Muted);
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(Ui.Icon(kind.Glyph, 11.5, Ui.Accent).Margin(0, 0, 6, 0));
            head.Children.Add(title);

            var value = Ui.Label("…", config.Type == "note" ? 13 : 23, weight: FontWeights.SemiBold);
            value.FontFamily = Ui.DisplayFont;
            value.Tabular();
            value.Margin = new Thickness(0, 5, 0, 1);
            if (config.Type == "note")
            {
                value.TextWrapping = TextWrapping.Wrap;
                value.MaxHeight = 52;
                value.FontWeight = FontWeights.Normal;
            }

            var detail = Ui.Label("", 11.5, Ui.Muted);
            var body = new StackPanel();
            body.Children.Add(head);
            body.Children.Add(value);
            body.Children.Add(detail);

            var remove = Ui.IconButton(Icons.Close, () => Remove(config), "Убрать виджет", 20, 8);
            remove.HorizontalAlignment = HorizontalAlignment.Right;
            remove.VerticalAlignment = VerticalAlignment.Top;
            remove.Margin = new Thickness(0, 5, 5, 0);
            remove.Opacity = 0;

            var card = new Grid { Width = 186, Height = 96, Margin = new Thickness(0, 0, 8, 8) };
            card.Children.Add(Ui.Card(body, 16, new Thickness(14, 11, 12, 10)));
            card.Children.Add(remove);
            card.MouseEnter += (_, _) => remove.Opacity = 1;
            card.MouseLeave += (_, _) => remove.Opacity = 0;
            var cascadeShift = new TranslateTransform(0, 12);
            card.RenderTransform = cascadeShift;
            card.Opacity = 0;
            var delay = TimeSpan.FromMilliseconds(_cards.Children.Count * 28);
            card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(260)) { BeginTime = delay, EasingFunction = Ui.EaseOut });
            cascadeShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(300)) { BeginTime = delay, EasingFunction = Ui.EaseOut });
            _cards.Children.Add(card);
            _live.Add(new LiveCard(config, value, detail));
        }

        if (_live.Count == 0)
        {
            _cards.Children.Add(EmptyState(
                Icons.Widgets,
                "Пока нет ни одного виджета",
                "Нажмите «Добавить» и соберите свой набор: система, погода, курс монеты или часы другого города",
                boxHeight: 140));
        }

        Update(force: true);
        FitHeight();
    }

    /// <summary>Высота под реальное число рядов карточек: четыре карточки в ряд на стандартной ширине панели.</summary>
    private void FitHeight()
    {
        const double perRow = 194; // карточка 186 + правый отступ 8
        var width = IslandMotion.PanelWidth - PanelView.SidePadding * 2 + 8;
        var columns = Math.Max(1, (int)(width / perRow));
        var rows = _live.Count == 0 ? 1 : (_live.Count + columns - 1) / columns;
        var contentHeight = _live.Count == 0 ? 140 : rows * 104 - 8 + 4;
        SetHeight(FitListHeight(2, contentHeight, 152, 440));
    }

    private static string TitleOf(WidgetSettings config, string fallback)
    {
        return config.Type switch
        {
            "crypto" => config.Param.Length > 0 ? char.ToUpperInvariant(config.Param[0]) + config.Param[1..] : fallback,
            "clock" => config.Param.Length > 0 ? config.Param.Split('/')[^1].Replace('_', ' ') : "Местное время",
            "json" => config.Param.Split('|')[0].Trim() is { Length: > 0 } name ? name : fallback,
            _ => fallback
        };
    }

    /// <summary>Быстрые блоки обновляются каждую секунду, сетевые — раз в двадцать секунд (сами ответы кэшируются на минуту).</summary>
    private void Update(bool force)
    {
        _ticks++;
        var network = force || _ticks % 20 == 0;
        var today = DateTime.Now.Date;
        foreach (var card in _live)
        {
            var config = card.Config;
            var value = card.Value;
            var detail = card.Detail;
            switch (config.Type)
            {
                case "system":
                    var stats = Services.Stats;
                    SetText(value, $"ЦП {stats.Cpu}%");
                    SetText(detail, $"ОЗУ {stats.RamUsedGb:0.0} из {stats.RamTotalGb:0} ГБ" + (stats.Gpu is { } gpu ? $" · ГП {gpu}%" : ""));
                    SetBrush(value, stats.Cpu >= 90 ? Ui.Orange : Ui.Text);
                    break;

                case "temp":
                    // Видеокарту сообщает графическое ядро Windows, систему — термозона ACPI.
                    // Датчик ядер процессора Windows без драйвера производителя не отдаёт.
                    var heat = Services.Stats;
                    if (!heat.Detailed)
                    {
                        SetText(value, "…");
                        SetText(detail, "");
                    }
                    else if (heat.GpuTemperature is { } gpuHeat)
                    {
                        SetText(value, gpuHeat + "°");
                        SetText(detail, heat.ZoneTemperature is { } boardHeat ? $"Видеокарта · система {boardHeat}°" : "Видеокарта");
                        SetBrush(value, gpuHeat >= 85 ? Ui.Orange : Ui.Text);
                    }
                    else if (heat.ZoneTemperature is { } systemHeat)
                    {
                        SetText(value, systemHeat + "°");
                        SetText(detail, "Система");
                        SetBrush(value, systemHeat >= 90 ? Ui.Orange : Ui.Text);
                    }
                    else
                    {
                        SetText(value, "—");
                        SetText(detail, "Датчики недоступны");
                        SetBrush(value, Ui.Text);
                    }

                    break;

                case "weather":
                    if (Services.Weather is { } report)
                    {
                        SetText(value, WeatherReport.Sign(report.Temperature) + "°");
                        SetText(detail, $"{report.Place} · {WeatherReport.Describe(report.Code)}");
                    }
                    else
                    {
                        SetText(value, "—");
                        SetText(detail, "Город не задан");
                    }

                    break;

                case "event":
                    if (Services.Calendar.Next(DateTime.Now) is { } next)
                    {
                        SetText(value, next.Start.Date == today ? next.Start.ToString("HH:mm") : next.Start.ToString("d MMM", Russian));
                        SetText(detail, next.Title);
                    }
                    else
                    {
                        SetText(value, "—");
                        SetText(detail, "Событий нет");
                    }

                    break;

                case "battery":
                    // Только батарея: полный снимок статуса перебирал бы ещё и окна ради раскладки.
                    var power = SystemStatusReader.Battery();
                    SetText(value, power.HasBattery ? power.Percent + "%" : "—");
                    SetText(detail, !power.HasBattery ? "Батареи нет" : power.Charging ? "Заряжается" : "От батареи");
                    SetBrush(value, power is { HasBattery: true, Charging: false, Percent: <= 20 } ? Ui.Danger : Ui.Text);
                    break;

                case "clock":
                    if (!card.ZoneResolved)
                    {
                        card.ZoneResolved = true;
                        card.Zone = config.Param.Length > 0 && TimeZoneInfo.TryFindSystemTimeZoneById(config.Param, out var found) ? found : null;
                    }

                    var zone = card.Zone;
                    var time = zone is null ? DateTime.Now : TimeZoneInfo.ConvertTime(DateTime.UtcNow, zone);
                    SetText(value, time.ToString("HH:mm"));
                    SetText(detail, config.Param.Length > 0 && zone is null ? "Пояс не найден" : time.ToString("d MMMM", Russian));
                    break;

                case "note":
                    SetText(value, config.Param);
                    break;

                case "crypto" when network:
                    _ = LoadAsync(value, detail, Services.Widgets.CryptoAsync(config.Param), "Монета не найдена");
                    break;

                case "json" when network:
                    var parts = config.Param.Split('|', StringSplitOptions.TrimEntries);
                    if (parts.Length >= 3)
                        _ = LoadAsync(value, detail, Services.Widgets.JsonAsync(parts[1], parts[2]), "Нет данных");
                    else
                    {
                        SetText(value, "—");
                        SetText(detail, "Нужно: название | адрес | путь");
                    }

                    break;
            }
        }
    }

    // Присваивание текста заставляет WPF заново измерить и перерисовать элемент, поэтому
    // в ежесекундном обновлении меняем только то, что действительно изменилось.
    private static void SetText(TextBlock block, string text)
    {
        if (block.Text != text)
            block.Text = text;
    }

    private static void SetBrush(TextBlock block, Brush brush)
    {
        if (!ReferenceEquals(block.Foreground, brush))
            block.Foreground = brush;
    }

    /// <summary>Живой блок страницы: элементы и то, что уже вычислено для него.</summary>
    private sealed class LiveCard(WidgetSettings config, TextBlock value, TextBlock detail)
    {
        public WidgetSettings Config { get; } = config;

        public TextBlock Value { get; } = value;

        public TextBlock Detail { get; } = detail;

        /// <summary>Часовой пояс ищется по реестру Windows один раз, а не каждую секунду.</summary>
        public TimeZoneInfo? Zone { get; set; }

        public bool ZoneResolved { get; set; }
    }

    private static async Task LoadAsync(TextBlock value, TextBlock detail, Task<Platform.Widgets.WidgetValue?> load, string missing)
    {
        var result = await load;
        if (result is null)
        {
            if (value.Text == "…")
                (value.Text, detail.Text) = ("—", missing);
            return;
        }

        value.Text = result.Value;
        detail.Text = result.Detail;
        detail.Foreground = result.Good switch
        {
            true => Ui.Green,
            false => Ui.Danger,
            _ => Ui.Muted
        };
    }
}
