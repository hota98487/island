using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Island.App.Controls;
using Island.App.Host;
using Island.App.Pages;
using Island.Core.Motion;
using Island.Platform.Shell;
using Island.Platform.Status;
using Island.Platform.Weather;

namespace Island.App.Overlay;

/// <summary>Страница раскрытой панели.</summary>
internal interface IIslandPage
{
    string Id { get; }

    FrameworkElement View { get; }

    /// <summary>Высота содержимого страницы без шапки и нижней полоски.</summary>
    double PreferredHeight { get; }

    /// <summary>Показывать ли под страницей полоску быстрого доступа.</summary>
    bool ShowsStrip { get; }

    event Action? HeightChanged;

    void OnShown();

    void OnHidden();

    /// <summary>Кадр анимации, пока страница на экране.</summary>
    void Tick(double level, bool playing, double dt)
    {
    }

    /// <summary>Страница сама принимает брошенные на остров данные. Ложь — их заберёт полка.</summary>
    bool AcceptDrop(IDataObject data) => false;

    void ApplySettings()
    {
    }
}

/// <summary>Пункт выпадающего меню внутри панели.</summary>
internal sealed record MenuEntry(string Text, Action? Run, string? Glyph = null, bool Selected = false, string? Hint = null, Action? Remove = null);

/// <summary>
/// Раскрытая панель: шапка с вкладками и статусом, страница, нижняя полоска быстрого доступа.
/// Поверх лежат уведомление, подсказка при перетаскивании и выпадающее меню — всё внутри
/// силуэта острова, без отдельных окон.
/// </summary>
internal sealed class PanelView : Grid
{
    public const double HeaderHeight = 50;
    public const double StripHeight = 44;
    public const double BottomPadding = 14;
    public const double SidePadding = 18;

    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    private readonly IslandServices _services;
    private readonly IslandWindow _window;
    private readonly IslandActions _actions;
    private readonly Dictionary<string, IIslandPage> _pages = [];
    private readonly Grid _pageHost = new() { Margin = new Thickness(SidePadding, 0, SidePadding, 0) };
    private readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Border _stripHost = new() { Height = StripHeight, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, BottomPadding - 4) };

    // Шапка
    private readonly CharacterView _character = new() { Width = 28, Height = 28 };
    private readonly Button _homeTab;
    private readonly Button _chatTab;
    private readonly Button _clipTab;
    private readonly Button _shelfTab;
    private readonly Button _activeExtraTab;
    private readonly TextBlock _activeExtraIcon = Ui.Icon("", 13);
    private readonly TextBlock _activeExtraText = Ui.Label("", 12.5);
    private readonly Button _moreTab;
    private readonly Button _recordChip;
    private readonly Button _privacyChip;
    private readonly TextBlock _privacyIcon = Ui.Icon(Icons.Microphone, 12, Ui.Orange);
    private readonly TextBlock _privacyText = Ui.Label("", 12, Ui.Orange, FontWeights.Medium);
    private readonly TextBlock _recordTime = Ui.Label("", 12.5, weight: FontWeights.SemiBold);
    private readonly TextBlock _status = Ui.Label("", 12, Ui.Faint);
    private readonly Button _weatherChip;
    private readonly WeatherIcon _weatherIcon = new(17);
    private readonly TextBlock _temperature = Ui.Label("", 12.5, Ui.Muted, FontWeights.Medium);
    private readonly TextBlock _time = Ui.Label("", 13.5, weight: FontWeights.SemiBold);
    private readonly Button _pin;
    private readonly TextBlock _trial = Ui.Label("", 11.5, Ui.Orange, FontWeights.Medium);

    // Слои поверх страницы
    private readonly Border _toast = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _toastIcon = Ui.Icon("", 14);
    private readonly TextBlock _toastText = Ui.Label("", 12.5, weight: FontWeights.Medium);
    private readonly Border _dropHint;
    private readonly Grid _menuLayer = new() { Visibility = Visibility.Collapsed, Background = Brushes.Transparent };
    private readonly Border _menu = new();

    private IIslandPage? _page;
    private Action? _toastClick;
    private bool _shown;

    public PanelView(IslandServices services, IslandWindow window, IslandActions actions)
    {
        _services = services;
        _window = window;
        _actions = actions;
        Width = IslandMotion.PanelWidth;

        RowDefinitions.Add(new RowDefinition { Height = new GridLength(HeaderHeight) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // ── Шапка ──
        _homeTab = Ui.ChipButton(Icons.Home, "Главная", () => Navigate("home"));
        _chatTab = Ui.ChipButton(Icons.Sparkle, "Чат", () => Navigate("chat"));
        _clipTab = Ui.ChipButton(Icons.Clipboard, "Буфер", () => Navigate("clipboard"));
        _shelfTab = Ui.ChipButton(Icons.Shelf, "Полка", () => Navigate("shelf"));
        foreach (var tab in new[] { _homeTab, _chatTab, _clipTab, _shelfTab })
        {
            tab.Padding = new Thickness(10, 5, 10, 5);
            tab.Margin = new Thickness(1, 0, 1, 0);
        }

        var extraContent = new StackPanel { Orientation = Orientation.Horizontal };
        extraContent.Children.Add(_activeExtraIcon.Margin(0, 0, 6, 0));
        extraContent.Children.Add(_activeExtraText);
        _activeExtraTab = new Button
        {
            Style = Ui.Style("IslandChipButton"),
            Content = extraContent,
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(1, 0, 1, 0),
            Visibility = Visibility.Collapsed,
            Tag = "on"
        };
        _activeExtraTab.Click += (_, _) => Navigate("home");

        _moreTab = Ui.IconButton(Icons.More, () => { }, "Все разделы", 28, 13);
        _moreTab.Margin = new Thickness(2, 0, 0, 0);
        _moreTab.Click += (_, _) => ShowAllPagesMenu();

        var recordContent = new StackPanel { Orientation = Orientation.Horizontal };
        recordContent.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = Ui.Danger, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
        recordContent.Children.Add(_recordTime);
        recordContent.Children.Add(Ui.Label("Стоп", 12.5, Ui.Muted).Margin(8, 0, 0, 0));
        _recordChip = new Button { Style = Ui.Style("IslandChipButton"), Content = recordContent, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 8, 0), ToolTip = "Остановить запись экрана" };
        _recordChip.Click += (_, _) => _actions.Run("record");

        var privacyContent = new StackPanel { Orientation = Orientation.Horizontal };
        privacyContent.Children.Add(_privacyIcon.Margin(0, 0, 6, 0));
        _privacyText.MaxWidth = 150;
        privacyContent.Children.Add(_privacyText);
        _privacyChip = new Button { Style = Ui.Style("IslandChipButton"), Tag = "flat", Content = privacyContent, Padding = new Thickness(8, 5, 9, 5), Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 6, 0) };
        _privacyChip.Click += (_, _) => IslandActions.OpenExternal(_services.Privacy.MicrophoneInUse ? "ms-settings:privacy-microphone" : "ms-settings:privacy-webcam");

        var weatherContent = new StackPanel { Orientation = Orientation.Horizontal };
        weatherContent.Children.Add(_weatherIcon);
        weatherContent.Children.Add(_temperature.Margin(5, 0, 0, 0));
        _weatherChip = new Button { Style = Ui.Style("IslandChipButton"), Tag = "flat", Padding = new Thickness(7, 5, 7, 5), Content = weatherContent, ToolTip = "Погода" };
        _weatherChip.Click += (_, _) => Navigate("weather");

        _pin = Ui.IconButton(Icons.Pin, _window.TogglePin, "Закрепить панель раскрытой", 30, 13);
        var settings = Ui.IconButton(Icons.Settings, _actions.OpenSettings, "Настройки", 30, 14);

        var characterButton = Ui.BareButton(_character, () => Navigate(_page?.Id == "heroes" ? "home" : "heroes"), new Thickness(3));
        characterButton.ToolTip = "Персонаж острова — нажмите, чтобы сменить";
        characterButton.Margin = new Thickness(0, 0, 8, 0);
        characterButton.VerticalAlignment = VerticalAlignment.Center;

        var header = Ui.Columns("auto", "auto", "*", "auto");
        header.Margin = new Thickness(SidePadding, 8, SidePadding - 4, 0);
        header.Children.Add(characterButton.At(0, 0));

        var tabsRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        tabsRow.Children.Add(_homeTab);
        tabsRow.Children.Add(_chatTab);
        tabsRow.Children.Add(_clipTab);
        tabsRow.Children.Add(_shelfTab);
        tabsRow.Children.Add(_activeExtraTab);
        tabsRow.Children.Add(_moreTab);
        var tabsCapsule = new Border
        {
            Child = tabsRow,
            Background = Ui.Overlay,
            BorderBrush = Ui.OverlayStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(3, 2, 3, 2),
            VerticalAlignment = VerticalAlignment.Center
        };
        header.Children.Add(tabsCapsule.At(0, 1));

        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(_privacyChip);
        right.Children.Add(_recordChip);
        right.Children.Add(_trial.Margin(0, 0, 10, 0));
        right.Children.Add(_status.Margin(0, 0, 6, 0));
        right.Children.Add(_weatherChip);
        right.Children.Add(_time.Margin(5, 0, 6, 0));
        right.Children.Add(_pin);
        right.Children.Add(settings);
        header.Children.Add(right.At(0, 3));
        Children.Add(header.At(0, 0));

        // ── Страница и минималистичный нижний док ──
        Children.Add(_pageHost.At(1, 0));
        var dockPlate = new Border
        {
            Child = _strip,
            Background = Ui.Overlay,
            BorderBrush = Ui.OverlayStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(15),
            Padding = new Thickness(6, 3, 6, 3),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _stripHost.Child = dockPlate;
        Children.Add(_stripHost.At(1, 0));

        // ── Уведомление ──
        var toastRow = new StackPanel { Orientation = Orientation.Horizontal };
        toastRow.Children.Add(_toastIcon.Margin(0, 0, 8, 0));
        toastRow.Children.Add(_toastText);
        _toastText.MaxWidth = 520;
        _toast.Child = toastRow;
        _toast.Background = Ui.ToastBack;
        _toast.BorderBrush = Ui.Stroke;
        _toast.BorderThickness = new Thickness(1);
        _toast.CornerRadius = new CornerRadius(13);
        _toast.Padding = new Thickness(13, 7, 14, 7);
        _toast.HorizontalAlignment = HorizontalAlignment.Center;
        _toast.VerticalAlignment = VerticalAlignment.Bottom;
        _toast.Margin = new Thickness(0, 0, 0, BottomPadding + 2);
        _toast.Cursor = Cursors.Hand;
        _toast.MouseLeftButtonUp += (_, _) =>
        {
            var click = _toastClick;
            ShowToast(null);
            click?.Invoke();
        };
        Children.Add(_toast.At(0, 0, 2));

        // ── Подсказка при перетаскивании ──
        var dropText = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        dropText.Children.Add(Ui.Icon(Icons.Shelf, 28, Ui.Accent));
        dropText.Children.Add(Ui.Label("Отпустите — файл ляжет на полку", 15, weight: FontWeights.SemiBold).Margin(0, 10, 0, 0));
        _dropHint = new Border
        {
            Child = dropText,
            Background = Ui.Shade,
            BorderBrush = Ui.Accent,
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(26),
            Margin = new Thickness(10, 8, 10, 10),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        Children.Add(_dropHint.At(0, 0, 2));

        // ── Меню ──
        _menu.Background = Ui.Surface;
        _menu.BorderBrush = Ui.SurfaceStroke;
        _menu.BorderThickness = new Thickness(1);
        _menu.CornerRadius = new CornerRadius(14);
        _menu.Padding = new Thickness(5);
        _menu.HorizontalAlignment = HorizontalAlignment.Left;
        _menu.VerticalAlignment = VerticalAlignment.Top;
        _menu.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 22, ShadowDepth = 6, Direction = 270, Opacity = 0.45, Color = Colors.Black };
        _menuLayer.Children.Add(_menu);
        _menuLayer.MouseLeftButtonDown += (_, args) =>
        {
            if (ReferenceEquals(args.OriginalSource, _menuLayer))
                CloseMenu();
        };
        Children.Add(_menuLayer.At(0, 0, 2));

        services.Ticked += RefreshHeader;
        services.WeatherChanged += RefreshHeader;
        services.Recorder.StateChanged += RefreshHeader;
        services.License.Changed += RefreshHeader;

        BuildStrip();
        Navigate("home");
        RefreshHeader();
    }

    /// <summary>Полная высота панели под текущую страницу.</summary>
    public double DesiredHeight { get; private set; } = 316;

    public string CurrentPage => _page?.Id ?? "home";

    public IslandWindow Window => _window;

    public IslandServices Services => _services;

    public IslandActions Actions => _actions;

    // ── Навигация ────────────────────────────────────────────────────────────

    public void Navigate(string id)
    {
        id = id.Trim().ToLowerInvariant();
        if (_page?.Id == id)
            return;

        var page = Resolve(id);
        if (page is null)
            return;

        CloseMenu();
        if (_page is not null)
        {
            _page.HeightChanged -= UpdateHeight;
            if (_shown)
                _page.OnHidden();
            _pageHost.Children.Remove(_page.View);
        }

        _page = page;
        page.HeightChanged += UpdateHeight;
        page.View.VerticalAlignment = VerticalAlignment.Top;
        _pageHost.Children.Add(page.View);
        if (_shown)
        {
            page.OnShown();
            Ui.Rise(page.View);
            _window.PulseEdge(0.5, 52);
        }

        _homeTab.Tag = id == "home" ? "on" : "flat";
        _chatTab.Tag = id == "chat" ? "on" : "flat";
        _clipTab.Tag = id == "clipboard" ? "on" : "flat";
        _shelfTab.Tag = id == "shelf" ? "on" : "flat";

        if (id is not ("home" or "chat" or "clipboard" or "shelf") && StripItems.TryGetValue(id, out var extra))
        {
            _activeExtraIcon.Text = extra.Glyph;
            _activeExtraText.Text = extra.Title;
            _activeExtraTab.Visibility = Visibility.Visible;
        }
        else
        {
            _activeExtraTab.Visibility = Visibility.Collapsed;
        }

        foreach (var child in _strip.Children.OfType<Button>())
            child.Background = Equals(child.DataContext, id) ? Ui.Accent : Brushes.Transparent;
        UpdateHeight();
    }

    public void OnShown()
    {
        _shown = true;
        RefreshHeader();
        _page?.OnShown();
    }

    public void OnHidden()
    {
        _shown = false;
        CloseMenu();
        _page?.OnHidden();
    }

    public void Tick(Point cursor, double level, bool playing, double dt, bool visible)
    {
        if (!visible)
            return;

        if (_character.IsVisible && PresentationSource.FromVisual(_character) is not null)
            _character.Tick(_window.TranslatePoint(cursor, _character), playing ? level : 0, dt);
        _page?.Tick(level, playing, dt);
    }

    public void ApplySettings()
    {
        _character.CharacterId = _services.Settings.Current.CharacterId;
        BuildStrip();
        foreach (var page in _pages.Values)
            page.ApplySettings();
        UpdateHeight();
        RefreshHeader();
    }

    /// <summary>Центры ключевых элементов в физических пикселях экрана (пусто, пока панель скрыта).</summary>
    public Dictionary<string, int[]> DebugPoints()
    {
        var points = new Dictionary<string, int[]>();
        if (!_shown || PresentationSource.FromVisual(this) is null)
            return points;

        void Add(string name, FrameworkElement? element)
        {
            if (element is null || !element.IsVisible || element.ActualWidth <= 0)
                return;
            var point = element.PointToScreen(new Point(element.ActualWidth / 2, element.ActualHeight / 2));
            points[name] = [(int)point.X, (int)point.Y];
        }

        Add("home", _homeTab);
        Add("chat", _chatTab);
        Add("pin", _pin);
        Add("strip", _strip.Children.OfType<FrameworkElement>().FirstOrDefault());
        if (_page is ChatPage chat)
            Add("input", chat.InputBox);
        if (_page is ClipboardPage clipboard)
            Add("search", clipboard.SearchBox);
        return points;
    }

    public void AskChat(string text)
    {
        if (Resolve("chat") is ChatPage chat)
            chat.Ask(text);
    }

    /// <summary>Открывает переводчик с этим текстом.</summary>
    public void Translate(string text)
    {
        if (Resolve("translate") is TranslatePage page)
            page.Show(text);
    }

    public bool IsMenuOpen => _menuLayer.Visibility == Visibility.Visible;

    /// <summary>Переходит к соседней вкладке шапки: жест «провести по шапке».</summary>
    public void StepTab(int direction)
    {
        string[] order = ["home", "chat", "clipboard", "shelf"];
        var index = Array.IndexOf(order, CurrentPage);
        var next = index < 0 ? 0 : (index + direction + order.Length) % order.Length;
        Navigate(order[next]);
    }

    public void EnableDemo()
    {
        foreach (var page in _pages.Values)
            page.ApplySettings();
        if (Resolve("chat") is ChatPage chat)
            chat.LoadDemo();
    }

    private IIslandPage? Resolve(string id)
    {
        if (_pages.TryGetValue(id, out var existing))
            return existing;

        IIslandPage? page = id switch
        {
            "home" => new HomePage(this),
            "chat" => new ChatPage(this),
            "clipboard" => new ClipboardPage(this),
            "shelf" => new ShelfPage(this),
            "notes" => new NotesPage(this),
            "timers" => new TimersPage(this),
            "weather" => new WeatherPage(this),
            "control" => new ControlPage(this),
            "heroes" => new HeroesPage(this),
            "qr" => new QrPage(this),
            "calendar" => new CalendarPage(this),
            "shots" => new ShotsPage(this),
            "translate" => new TranslatePage(this),
            "widgets" => new WidgetsPage(this),
            "phone" => new PhonePage(this),
            "mixer" => new MixerPage(this),
            "snippets" => new SnippetsPage(this),
            "pomodoro" => new PomodoroPage(this),
            "recent" => new RecentPage(this),
            _ => null
        };
        if (page is not null)
            _pages[id] = page;
        return page;
    }

    private void UpdateHeight()
    {
        if (_page is null)
            return;

        var strip = _page.ShowsStrip && _services.Settings.Current.HomeShowStrip;
        _stripHost.Visibility = strip ? Visibility.Visible : Visibility.Collapsed;
        DesiredHeight = HeaderHeight + _page.PreferredHeight + (strip ? StripHeight : 0) + BottomPadding;
    }

    // ── Нижняя полоска ───────────────────────────────────────────────────────

    private static readonly Dictionary<string, (string Glyph, string Title)> StripItems = new()
    {
        ["clipboard"] = (Icons.Clipboard, "Буфер"),
        ["shelf"] = (Icons.Shelf, "Полка"),
        ["snippets"] = (Icons.Snippet, "Шаблоны"),
        ["notes"] = (Icons.Note, "Заметки"),
        ["timers"] = (Icons.Timer, "Таймеры"),
        ["pomodoro"] = (Icons.Focus, "Помодоро"),
        ["calendar"] = (Icons.Calendar, "Календарь"),
        ["weather"] = (Icons.Sun, "Погода"),
        ["control"] = (Icons.Control, "Центр"),
        ["widgets"] = (Icons.Widgets, "Виджеты"),
        ["shots"] = (Icons.Gallery, "Снимки"),
        ["recent"] = (Icons.History, "Недавние"),
        ["translate"] = (Icons.Translate, "Перевод"),
        ["phone"] = (Icons.Phone, "Телефон"),
        ["mixer"] = (Icons.Mixer, "Микшер"),
        ["heroes"] = (Icons.Emoji, "Герои"),
        ["qr"] = (Icons.Qr, "QR"),
        ["settings"] = (Icons.Settings, "Настройки")
    };

    public static IReadOnlyDictionary<string, (string Glyph, string Title)> StripCatalog => StripItems;

    private void ShowAllPagesMenu()
    {
        var entries = new List<MenuEntry>
        {
            new("Главная", () => Navigate("home"), Icons.Home, _page?.Id == "home"),
            new("Чат (Gemini · DeepSeek)", () => Navigate("chat"), Icons.Sparkle, _page?.Id == "chat"),
            new("Буфер обмена", () => Navigate("clipboard"), Icons.Clipboard, _page?.Id == "clipboard"),
            new("Полка для файлов", () => Navigate("shelf"), Icons.Shelf, _page?.Id == "shelf"),
            new("Шаблоны текста", () => Navigate("snippets"), Icons.Snippet, _page?.Id == "snippets"),
            new("", null),
            new("Заметки", () => Navigate("notes"), Icons.Note, _page?.Id == "notes"),
            new("Таймеры и напоминания", () => Navigate("timers"), Icons.Timer, _page?.Id == "timers"),
            new("Помодоро", () => Navigate("pomodoro"), Icons.Focus, _page?.Id == "pomodoro"),
            new("Календарь", () => Navigate("calendar"), Icons.Calendar, _page?.Id == "calendar"),
            new("Центр управления", () => Navigate("control"), Icons.Control, _page?.Id == "control"),
            new("Громкость приложений", () => Navigate("mixer"), Icons.Mixer, _page?.Id == "mixer"),
            new("Виджеты", () => Navigate("widgets"), Icons.Widgets, _page?.Id == "widgets"),
            new("Погода", () => Navigate("weather"), Icons.Sun, _page?.Id == "weather"),
            new("Переводчик", () => Navigate("translate"), Icons.Translate, _page?.Id == "translate", "Ctrl+Alt+T"),
            new("История снимков", () => Navigate("shots"), Icons.Gallery, _page?.Id == "shots"),
            new("Недавние файлы", () => Navigate("recent"), Icons.History, _page?.Id == "recent"),
            new("Телефон", () => Navigate("phone"), Icons.Phone, _page?.Id == "phone"),
            new("QR-код", () => Navigate("qr"), Icons.Qr, _page?.Id == "qr"),
            new("Персонажи", () => Navigate("heroes"), Icons.Emoji, _page?.Id == "heroes"),
            new("", null),
            new("Настроить Главную…", () => _actions.OpenSettings("home"), Icons.Edit),
            new("Все настройки…", _actions.OpenSettings, Icons.Settings)
        };
        ShowMenu(_moreTab, entries, 255);
    }

    private static readonly Dictionary<string, ImageSource?> AppIcons = new(StringComparer.OrdinalIgnoreCase);

    private void BuildStrip()
    {
        _strip.Children.Clear();
        foreach (var id in _services.Settings.Current.QuickStrip)
        {
            if (!StripItems.TryGetValue(id, out var item))
                continue;

            var button = Ui.IconButton(item.Glyph, () =>
            {
                if (id == "settings")
                    _actions.OpenSettings();
                else if (_page?.Id == id)
                    Navigate("home");
                else
                    Navigate(id);
            }, item.Title, 32, 15);
            button.DataContext = id;
            button.Background = _page?.Id == id ? Ui.Accent : Brushes.Transparent;
            button.Margin = new Thickness(3, 0, 3, 0);
            _strip.Children.Add(button);
        }

        // Закреплённые программы — справа от разделов, отделены тонкой чертой.
        var apps = _services.Settings.Current.PinnedApps;
        if (apps.Count == 0)
            return;

        if (_strip.Children.Count > 0)
            _strip.Children.Add(new Border { Width = 1, Height = 18, Background = Ui.Stroke, Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });

        foreach (var app in apps.ToList())
        {
            var entry = new AppEntry(app.Name, app.ShellId, app.InAppsFolder);
            Button? button = null;
            button = Ui.IconButton(Icons.App, () => LaunchPinned(entry), app.Name, 32, 15);
            button.Margin = new Thickness(3, 0, 3, 0);
            button.MouseRightButtonUp += (_, args) =>
            {
                args.Handled = true;
                ShowMenu(button, [
                    new MenuEntry(app.Name, null, Icons.App),
                    new MenuEntry("Убрать из полоски", () => _actions.TogglePinnedApp(entry), Icons.Close),
                    new MenuEntry("Настроить полоску…", () => _actions.OpenSettings("home"), Icons.Settings)
                ], 230);
            };
            _ = LoadAppIconAsync(entry.ParsingName, button);
            _strip.Children.Add(button);
        }
    }

    private void LaunchPinned(AppEntry entry)
    {
        AppCatalog.Launch(entry);
        _window.PulseEdge(0.5, 70);
        if (!_window.IsPinned)
            _window.Collapse();
    }

    private static async Task LoadAppIconAsync(string parsingName, Button button)
    {
        if (!AppIcons.TryGetValue(parsingName, out var source))
        {
            var image = await Task.Run(() => ShellThumbnail.Get(parsingName, 40, iconOnly: true));
            source = image is null ? null : Ui.Bitmap(image);
            AppIcons[parsingName] = source;
        }

        if (source is not null)
            button.Content = new Image { Source = source, Width = 20, Height = 20 };
    }

    // ── Шапка ────────────────────────────────────────────────────────────────

    public void RefreshHeader()
    {
        if (!_shown)
            return;

        var now = DateTime.Now;
        _time.Text = now.ToString("HH:mm", CultureInfo.InvariantCulture);
        _time.ToolTip = now.ToString("dddd, d MMMM", Russian);

        var snapshot = SystemStatusReader.Capture();
        var parts = new List<string> { snapshot.Layout };
        if (snapshot.HasBattery)
            parts.Add(snapshot.BatteryPercent + "%" + (snapshot.IsCharging ? " ⚡" : ""));
        if (snapshot.CapsLock)
            parts.Add("CAPS");
        if (_services.Vpn.IsConnected)
            parts.Add("VPN");
        _status.Text = string.Join("  ·  ", parts);
        _status.Foreground = snapshot is { HasBattery: true, IsCharging: false, BatteryPercent: <= 20 } ? Ui.Danger : Ui.Faint;

        var report = _services.Weather;
        _weatherChip.Visibility = report is null ? Visibility.Collapsed : Visibility.Visible;
        if (report is not null)
        {
            _weatherIcon.Set(WeatherReport.Icon(report.Code), report.IsDay);
            _temperature.Text = WeatherReport.Sign(report.Temperature) + "°";
        }

        // Кто сейчас слушает микрофон или смотрит в камеру.
        var privacy = _services.Privacy;
        if (privacy.MicrophoneInUse || privacy.CameraInUse)
        {
            var names = privacy.MicrophoneApps.Concat(privacy.CameraApps).Distinct().ToList();
            _privacyIcon.Text = privacy.MicrophoneInUse ? Icons.Microphone : Icons.Camera;
            _privacyIcon.Foreground = privacy.CameraInUse ? Ui.Green : Ui.Orange;
            _privacyText.Foreground = _privacyIcon.Foreground;
            _privacyText.Text = names.Count == 0 ? (privacy.MicrophoneInUse ? "Микрофон" : "Камера") : names.Count <= 2 ? string.Join(", ", names) : $"{names[0]} и ещё {names.Count - 1}";
            _privacyChip.ToolTip = (privacy.MicrophoneInUse ? "Микрофон: " + (privacy.MicrophoneApps.Count > 0 ? string.Join(", ", privacy.MicrophoneApps) : "используется") : "")
                                   + (privacy.MicrophoneInUse && privacy.CameraInUse ? Environment.NewLine : "")
                                   + (privacy.CameraInUse ? "Камера: " + (privacy.CameraApps.Count > 0 ? string.Join(", ", privacy.CameraApps) : "используется") : "")
                                   + Environment.NewLine + "Нажмите — параметры конфиденциальности Windows";
            _privacyChip.Visibility = Visibility.Visible;
        }
        else
        {
            _privacyChip.Visibility = Visibility.Collapsed;
        }

        var recording = _services.Recorder.IsRecording;
        _recordChip.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        if (recording)
            _recordTime.Text = Ui.Clock(_services.Recorder.Elapsed);

        var license = _services.License.Status;
        _trial.Text = license.Kind switch
        {
            Core.Licensing.LicenseKind.Trial => $"Pro trial · {license.TrialDaysLeft} дн.",
            Core.Licensing.LicenseKind.Free => "Пробный срок окончен",
            _ => ""
        };
        _trial.Foreground = license.Kind == Core.Licensing.LicenseKind.Trial && license.TrialDaysLeft > 3 ? Ui.Faint : Ui.Orange;
        _trial.Visibility = _trial.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        _pin.Content = _window.IsPinned ? Icons.Pinned : Icons.Pin;
        _pin.Foreground = _window.IsPinned ? Ui.Accent : Ui.Text;
    }

    // ── Уведомление ──────────────────────────────────────────────────────────

    public void ShowToast(ToastInfo? toast)
    {
        if (toast is null)
        {
            _toastClick = null;
            if (_toast.Visibility == Visibility.Visible)
                Ui.Fade(_toast, 0, 140, () => _toast.Visibility = Visibility.Collapsed);
            return;
        }

        _toastClick = toast.Click;
        _toastText.Text = toast.Text.ReplaceLineEndings(" ");
        _toastIcon.Text = toast.Glyph;
        _toastIcon.Foreground = toast.Swatch is { } swatch
            ? new SolidColorBrush(swatch)
            : toast.Kind switch
            {
                "ok" => Ui.Green,
                "warn" => Ui.Orange,
                "error" => Ui.Danger,
                _ => Ui.Accent
            };
        if (toast.Swatch is not null)
            _toastIcon.Text = "●";
        _toast.Visibility = Visibility.Visible;
        Ui.Rise(_toast, 10, 200);
    }

    // ── Перетаскивание ───────────────────────────────────────────────────────

    /// <param name="textOnly">Истина — тащат только текст, без файлов и картинок.</param>
    public void ShowDropHint(bool visible, bool textOnly = false)
    {
        // Текст страница чата забирает себе как вопрос — там подсказка о полке была бы неправдой.
        // Файлы и картинки уходят на полку с любой страницы, в том числе с чата.
        var toShelf = !(textOnly && _page?.Id == "chat");
        _dropHint.Visibility = visible && toShelf ? Visibility.Visible : Visibility.Collapsed;
    }

    public void AcceptDrop(IDataObject data)
    {
        if (_page?.AcceptDrop(data) == true)
            return;

        var added = 0;
        if (data.GetData(DataFormats.FileDrop) is string[] files)
        {
            foreach (var file in files)
            {
                _services.Shelf.AddPath(file);
                added++;
            }
        }
        else if (data.GetDataPresent(DataFormats.Bitmap) && data.GetData(DataFormats.Bitmap) is System.Windows.Media.Imaging.BitmapSource bitmap)
        {
            _services.Shelf.AddImage(Ui.EncodePng(bitmap));
            added++;
        }
        else if (data.GetData(DataFormats.UnicodeText) is string text && text.Trim().Length > 0)
        {
            if (Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                _services.Shelf.AddLink(text);
            else
                _services.Shelf.AddText(text);
            added++;
        }

        if (added == 0)
            return;

        Navigate("shelf");
        _services.Notify(added == 1 ? "Положено на полку" : $"На полке +{added}", Icons.Shelf);
    }

    // ── Выпадающее меню ──────────────────────────────────────────────────────

    /// <summary>Показывает меню под элементом <paramref name="anchor"/>. Щелчок мимо закрывает его.</summary>
    public void ShowMenu(FrameworkElement anchor, IReadOnlyList<MenuEntry> entries, double width = 250)
    {
        var list = new StackPanel();
        foreach (var entry in entries)
        {
            if (entry.Text.Length == 0)
            {
                list.Children.Add(new Border { Height = 1, Background = Ui.Stroke, Margin = new Thickness(8, 4, 8, 4) });
                continue;
            }

            var row = Ui.Columns("auto", "*", "auto", "auto");
            if (entry.Glyph is not null)
                row.Children.Add(Ui.Icon(entry.Glyph, 13, entry.Run is null ? Ui.Faint : Ui.Muted).Margin(0, 0, 9, 0).At(0, 0));
            row.Children.Add(Ui.Label(entry.Text, 12.5, entry.Run is null ? Ui.Faint : Ui.Text).At(0, 1));
            if (entry.Hint is not null)
                row.Children.Add(Ui.Label(entry.Hint, 11.5, Ui.Faint).Margin(10, 0, 0, 0).At(0, 2));
            if (entry.Selected)
                row.Children.Add(Ui.Icon(Icons.Check, 11, Ui.Accent).Margin(10, 0, 0, 0).At(0, 3));
            if (entry.Remove is { } remove)
            {
                var delete = Ui.IconButton(Icons.Close, () =>
                {
                    CloseMenu();
                    remove();
                }, "Удалить", 22, 9);
                delete.Margin = new Thickness(6, 0, 0, 0);
                row.Children.Add(delete.At(0, 3));
            }

            var button = Ui.BareButton(row, () =>
            {
                CloseMenu();
                entry.Run?.Invoke();
            }, new Thickness(10, 7, 8, 7));
            button.IsEnabled = entry.Run is not null;
            if (entry.Run is null)
                button.Opacity = 1;
            list.Children.Add(button);
        }

        _menu.Width = width;
        _menu.Child = Ui.Scroll(list, Math.Max(120, ActualHeight - HeaderHeight - 30));

        var origin = anchor.TranslatePoint(new Point(0, anchor.ActualHeight + 5), this);
        var left = Math.Clamp(origin.X, 8, Math.Max(8, ActualWidth - width - 8));
        _menu.Margin = new Thickness(left, Math.Max(8, origin.Y), 0, 0);
        _menuLayer.Visibility = Visibility.Visible;
        Ui.Rise(_menu, -6, 150);
    }

    public bool CloseMenu()
    {
        if (_menuLayer.Visibility != Visibility.Visible)
            return false;

        _menuLayer.Visibility = Visibility.Collapsed;
        _menu.Child = null;
        return true;
    }
}

/// <summary>Поле ввода внутри острова: по щелчку окно получает фокус, чтобы в поле можно было печатать.</summary>
internal static class IslandInput
{
    public static T Attach<T>(T box, IslandWindow window) where T : Control
    {
        box.PreviewMouseLeftButtonDown += (_, _) =>
        {
            if (!box.IsKeyboardFocusWithin || !window.IsActive)
                window.BeginTextInput(box);
        };
        return box;
    }
}
