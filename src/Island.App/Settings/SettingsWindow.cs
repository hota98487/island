using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Island.App.Controls;
using Island.App.Host;
using Island.App.Overlay;
using Island.Core.Settings;
using Island.Platform.Update;
using Island.Platform.Storage;
using Microsoft.Win32;

namespace Island.App.Settings;

/// <summary>
/// Окно настроек. Слева разделы, справа параметры. Изменения применяются сразу:
/// остров перечитывает настройки после каждого сохранения.
/// </summary>
internal sealed class SettingsWindow : Window
{
    private static readonly (string Id, string Title, string Glyph)[] Sections =
    [
        ("appearance", "Внешний вид", Icons.Color),
        ("pill", "Пилюля и персонаж", Icons.Emoji),
        ("home", "Главная", Icons.Home),
        ("music", "Музыка", Icons.Music),
        ("chat", "Чат", Icons.Chat),
        ("capture", "Снимки и запись", Icons.Camera),
        ("data", "Данные и буфер", Icons.Clipboard),
        ("extras", "Функции", Icons.Sparkle),
        ("hotkeys", "Горячие клавиши", Icons.Keyboard),
        ("updates", "Обновления", Icons.Update)
    ];

    private readonly IslandServices _services;
    private readonly IslandActions _actions;
    private readonly IslandSettings _settings;
    private readonly StackPanel _content = new() { Margin = new Thickness(26, 22, 26, 26) };
    private readonly Dictionary<string, Button> _nav = [];
    private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private string _section = "appearance";

    public SettingsWindow(IslandServices services, IslandActions actions)
    {
        _services = services;
        _actions = actions;
        _settings = services.Settings.Current;

        Title = "Настройки Island";
        Width = 860;
        Height = 620;
        MinWidth = 720;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Ui.WindowBack;
        Foreground = Ui.Text;
        FontFamily = Ui.TextFont;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        if (App.Offscreen)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -20000;
            Top = 0;
            ShowActivated = false;
            ShowInTaskbar = false;
        }

        var root = Ui.Columns("220", "*");
        var side = new StackPanel { Margin = new Thickness(12, 18, 12, 12) };
        side.Children.Add(Ui.Label("Island", 20, weight: FontWeights.SemiBold).Margin(10, 0, 0, 2));
        side.Children.Add(Ui.Label("Версия " + UpdateService.CurrentVersion.ToString(3), 11.5, Ui.Faint).Margin(10, 0, 0, 14));
        foreach (var (id, title, glyph) in Sections)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(Ui.Icon(glyph, 14, Ui.Muted).Margin(0, 0, 11, 0));
            row.Children.Add(Ui.Label(title, 13));
            var button = Ui.BareButton(row, () => ShowSection(id), new Thickness(10, 8, 10, 8));
            button.Margin = new Thickness(0, 0, 0, 2);
            _nav[id] = button;
            side.Children.Add(button);
        }

        root.Children.Add(new Border { Child = side, Background = Ui.SideBack }.At(0, 0));
        root.Children.Add(Ui.Scroll(_content).At(0, 1));
        Content = root;

        _save.Tick += (_, _) =>
        {
            _save.Stop();
            _services.Settings.Save();
            IslandServices.ApplyStartup(_settings.StartWithWindows);
        };
        PreviewKeyDown += OnCaptureKey;
        Deactivated += (_, _) => EndCapture();
        Closed += (_, _) =>
        {
            EndCapture();
            if (_save.IsEnabled)
            {
                _save.Stop();
                _services.Settings.Save();
            }
        };
        ShowSection(_section);
    }

    public void ShowSection(string id)
    {
        if (Sections.All(section => section.Id != id))
            return;

        EndCapture();
        _section = id;
        foreach (var (key, button) in _nav)
            button.Background = key == id ? Ui.Chip : Brushes.Transparent;

        _content.Children.Clear();
        _content.Children.Add(Ui.Label(Sections.First(section => section.Id == id).Title, 22, weight: FontWeights.SemiBold).Margin(0, 0, 0, 14));
        switch (id)
        {
            case "appearance":
                BuildAppearance();
                break;
            case "pill":
                BuildPill();
                break;
            case "home":
                BuildHome();
                break;
            case "music":
                BuildMusic();
                break;
            case "chat":
                BuildChat();
                break;
            case "capture":
                BuildCapture();
                break;
            case "data":
                BuildData();
                break;
            case "extras":
                BuildExtras();
                break;
            case "hotkeys":
                BuildHotkeys();
                break;
            case "updates":
                BuildUpdates();
                break;
        }
    }

    /// <summary>Сохранение с короткой задержкой: ползунок и набор текста не пишут файл на каждый шаг.</summary>
    private void Commit()
    {
        _save.Stop();
        _save.Start();
    }

    // ── Разделы ──────────────────────────────────────────────────────────────

    private void BuildAppearance()
    {
        Group("Тема");
        ComboRow("Оформление", "Светлое и тёмное оформление острова, окна настроек и командной строки", [("dark", "Тёмное"), ("light", "Светлое"), ("system", "Как в Windows")], () => _settings.Theme, value =>
        {
            _settings.Theme = value;
            // Набор цветов ниже зависит от темы — раздел перестраивается после выбора.
            Dispatcher.BeginInvoke(() => ShowSection("appearance"));
        });

        var light = _settings.IsLight(Platform.Personalization.ThemeSwitch.IsDark());
        Group(light ? "Цвета · светлая тема" : "Цвета · тёмная тема");
        ColorRow("Акцент", "Полоса прогресса, текущая строка песни, выделения", () => _settings.AccentColor, value => _settings.AccentColor = value,
            "#0A84FF", "#BF5AF2", "#FF375F", "#FF453A", "#FF9F0A", "#FFD60A", "#30D158", "#64D2FF", "#8E8E93");
        if (light)
        {
            ColorRow("Пилюля", "Цвет свёрнутого острова", () => _settings.LightPillColor, value => _settings.LightPillColor = value,
                "#FFFFFF", "#F5F5F7", "#ECECF1", "#E5E5EA", "#EAF2FF", "#F3EEFF", "#FFF4EC");
            ColorRow("Панель", "Цвет раскрытого острова", () => _settings.LightPanelColor, value => _settings.LightPanelColor = value,
                "#F2F2F7", "#FFFFFF", "#F7F7FA", "#E9E9EE", "#EEF4FB", "#F4F0FA", "#FBF5F0");
        }
        else
        {
            ColorRow("Пилюля", "Цвет свёрнутого острова", () => _settings.PillColor, value => _settings.PillColor = value,
                "#000000", "#0B0B0F", "#121214", "#1C1C1E", "#102033", "#1C1228", "#1F1410");
            ColorRow("Панель", "Цвет раскрытого острова", () => _settings.PanelColor, value => _settings.PanelColor = value,
                "#1C1C1E", "#000000", "#111113", "#242426", "#14202E", "#201A2B", "#221A16");
        }

        SliderRow("Непрозрачность", "", 0.45, 1, () => _settings.Opacity, value => _settings.Opacity = value, value => $"{value:0%}");

        Group("Звуки");
        Toggle("Звуки интерфейса", "Тихие короткие ноты: раскрытие, уведомление, конец таймера и помодоро. Без них таймеры подают обычный звук Windows", () => _settings.UiSounds, value => _settings.UiSounds = value);
        SliderRow("Громкость звуков", "", 0, 1, () => _settings.SoundVolume, value => _settings.SoundVolume = Math.Round(value, 2), value => $"{value:0%}");
        var listen = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        foreach (var (kind, title) in new[] { ("open", "Раскрытие"), ("toast", "Уведомление"), ("success", "Готово"), ("alert", "Таймер") })
        {
            var chip = Ui.ChipButton(Icons.Play, title, () => UiSounds.Play(kind, Math.Max(0.05, _settings.SoundVolume)), "Прослушать");
            chip.Margin = new Thickness(0, 0, 6, 0);
            listen.Children.Add(chip);
        }

        _content.Children.Add(listen);

        Group("Поведение");
        Toggle("Жидкая кромка", "Нижний край колышется, пока остров «живой»: играет музыка или рядом курсор", () => _settings.LiquidWave, value => _settings.LiquidWave = value);
        ComboRow("Раскрывать панель", "", [("hover", "При наведении"), ("click", "По щелчку")], () => _settings.OpenMode, value => _settings.OpenMode = value);
        Toggle("Раскрывать у края экрана", "Достаточно упереть курсор в верхний край над пилюлей", () => _settings.EdgeSummon, value => _settings.EdgeSummon = value);
        SliderRow("Отступ от верхнего края", "", 0, 24, () => _settings.TopOffset, value => _settings.TopOffset = (int)Math.Round(value), value => $"{value:0} пикс");
        ComboRow("Положение", "У какого края экрана стоит остров. Слева и справа он раскрывается от края", [("left", "Слева"), ("center", "По центру"), ("right", "Справа")], () => _settings.Position, value => _settings.Position = value);
        SliderRow("Отступ от бокового края", "Когда остров слева или справа", 0, 300, () => _settings.SideMargin, value => _settings.SideMargin = (int)Math.Round(value), value => $"{value:0} пикс");
        ComboRow("Размер пилюли", "Высота свёрнутого острова и крупность его содержимого", [("small", "Маленькая"), ("medium", "Средняя"), ("large", "Большая")], () => _settings.PillSize, value => _settings.PillSize = value);
        Toggle("Скрывать в полноэкранных приложениях", "Игры, видео и презентации остров не перекрывает", () => _settings.HideInFullscreen, value => _settings.HideInFullscreen = value);
        Toggle("Переезжать на монитор с курсором", "Остров появляется там, где курсор подошёл к верхнему краю", () => _settings.FollowCursorMonitor, value => _settings.FollowCursorMonitor = value);
        Toggle("Запускать вместе с Windows", "", () => _settings.StartWithWindows, value => _settings.StartWithWindows = value);

        BuildHiddenApps();
    }

    /// <summary>Программы, при работе в которых остров прячется: плееры, игры, презентации.</summary>
    private void BuildHiddenApps()
    {
        Group("Скрывать для программ");
        Note("Пока активно окно такой программы, остров не показывается — даже если она не на весь экран. Укажите имя процесса (например, vlc, obs64, Telegram) или выберите из запущенных.");

        var list = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        void ShowList()
        {
            list.Children.Clear();
            foreach (var name in _settings.HiddenApps.ToList())
            {
                var chip = Ui.ChipButton(Icons.Close, name, () =>
                {
                    _settings.HiddenApps.RemoveAll(item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
                    Commit();
                    ShowList();
                }, "Убрать из списка");
                chip.Margin = new Thickness(0, 0, 6, 6);
                list.Children.Add(chip);
            }

            if (_settings.HiddenApps.Count == 0)
                list.Children.Add(Ui.Label("Список пуст", 12.5, Ui.Faint));
        }

        void Add(string name)
        {
            name = name.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name[..^4];
            if (name.Length == 0 || _settings.HiddenApps.Contains(name, StringComparer.OrdinalIgnoreCase))
                return;

            _settings.HiddenApps.Add(name);
            Commit();
            ShowList();
        }

        ShowList();
        _content.Children.Add(list);

        var running = Platform.Shell.ForegroundApp.WithWindows()
            .Select(item => (item.Process, item.Title.Length > 40 ? $"{item.Process} — {item.Title[..40]}…" : $"{item.Process} — {item.Title}"))
            .ToArray();
        var pick = Combo(running, "", value => Add(value));
        pick.Width = 300;
        var manual = Ui.Box("имя процесса");
        manual.Width = 150;
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(pick);
        line.Children.Add(manual.Margin(8, 0, 0, 0));
        line.Children.Add(Ui.ChipButton(Icons.Add, "Добавить", () =>
        {
            Add(manual.Text);
            manual.Text = "";
        }).Margin(6, 0, 0, 0));
        Row("Добавить программу", "Слева — из запущенных сейчас", line);
    }

    private void BuildPill()
    {
        Group("Что показывать в пилюле");
        Toggle("Время", "", () => _settings.PillShowTime, value => _settings.PillShowTime = value);
        Toggle("Погода", "Значок и температура", () => _settings.PillShowWeather, value => _settings.PillShowWeather = value);
        Toggle("Играющий трек", "Обложка, название и эквалайзер", () => _settings.PillShowMusic, value => _settings.PillShowMusic = value);
        Toggle("Системные уведомления Windows", "Показывать новые уведомления приложений прямо в острове", () => _settings.PillShowNotifications, value => _settings.PillShowNotifications = value);

        Group("Персонаж");
        var characters = CharacterView.Characters
            .Select(character => (character.Id, character.Name))
            .ToArray();
        ComboRow("Кто живёт на острове", "Следит за курсором, моргает и танцует под музыку", characters, () => _settings.CharacterId, value => _settings.CharacterId = value);
        Toggle("Показывать в пилюле", "В шапке раскрытой панели персонаж есть всегда", () => _settings.CharacterInPill, value => _settings.CharacterInPill = value);
    }

    private void BuildHome()
    {
        Group("Блоки вкладки");
        Toggle("Текст песни рядом с обложкой", "", () => _settings.HomeShowLyrics, value => _settings.HomeShowLyrics = value);
        Toggle("Сетка инструментов", "Восемь кнопок справа от плеера", () => _settings.HomeShowTools, value => _settings.HomeShowTools = value);
        Toggle("Полоска быстрого доступа", "Нижний ряд значков", () => _settings.HomeShowStrip, value => _settings.HomeShowStrip = value);

        Group("Кнопки сетки");
        var tools = IslandActions.Catalog.Select(tool => (tool.Id, tool.Title)).ToArray();
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 4, Margin = new Thickness(0, 0, 0, 6) };
        while (_settings.HomeTools.Count < 8)
            _settings.HomeTools.Add(IslandSettings.DefaultTools[_settings.HomeTools.Count]);
        for (var i = 0; i < 8; i++)
        {
            var slot = i;
            var combo = Combo(tools, _settings.HomeTools[slot], value =>
            {
                _settings.HomeTools[slot] = value;
                Commit();
            });
            combo.Margin = new Thickness(0, 0, 8, 8);
            grid.Children.Add(combo);
        }

        _content.Children.Add(grid);
        var reset = Ui.ChipButton(Icons.Refresh, "Вернуть стандартный набор", () =>
        {
            _settings.HomeTools = [.. IslandSettings.DefaultTools];
            Commit();
            ShowSection("home");
        });
        reset.HorizontalAlignment = HorizontalAlignment.Left;
        _content.Children.Add(reset);

        Group("Значки полоски");
        foreach (var (id, item) in PanelView.StripCatalog)
        {
            Toggle(item.Title, "", () => _settings.QuickStrip.Contains(id), value =>
            {
                _settings.QuickStrip.Remove(id);
                if (!value)
                    return;

                // Порядок значков — как в общем списке, независимо от порядка включения.
                var order = PanelView.StripCatalog.Keys.ToList();
                _settings.QuickStrip.Add(id);
                _settings.QuickStrip.Sort((left, right) => order.IndexOf(left).CompareTo(order.IndexOf(right)));
            });
        }

        BuildPinnedApps();
    }

    /// <summary>Программы в нижней полоске: список закреплённых, поиск по установленным, выбор файла.</summary>
    private void BuildPinnedApps()
    {
        Group("Программы в полоске");
        Note($"До {IslandSettings.MaxPinnedApps} программ справа от значков разделов — запуск одним щелчком. Закрепить можно и в командной строке: выберите приложение и нажмите Ctrl+P. Правая кнопка мыши на значке в полоске убирает его.");

        var pinned = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var results = new StackPanel();
        var search = Ui.Box("Найти установленную программу…");
        search.Width = 300;

        void ShowPinned()
        {
            pinned.Children.Clear();
            foreach (var app in _settings.PinnedApps.ToList())
            {
                var row = Ui.Columns("*", "auto");
                row.Margin = new Thickness(0, 0, 0, 4);
                var name = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                name.Children.Add(Ui.Icon(Icons.App, 13, Ui.Muted).Margin(0, 0, 9, 0));
                name.Children.Add(Ui.Label(app.Name.Length > 0 ? app.Name : System.IO.Path.GetFileNameWithoutExtension(app.ShellId), 13));
                row.Children.Add(name.At(0, 0));
                var entry = new Platform.Shell.AppEntry(app.Name, app.ShellId, app.InAppsFolder);
                row.Children.Add(Ui.ChipButton(Icons.Close, "Убрать", () =>
                {
                    _actions.TogglePinnedApp(entry);
                    ShowPinned();
                    ShowResults();
                }).At(0, 1));
                pinned.Children.Add(row);
            }

            if (_settings.PinnedApps.Count == 0)
                pinned.Children.Add(Ui.Label("Пока ничего не закреплено", 12.5, Ui.Faint));
        }

        void ShowResults()
        {
            results.Children.Clear();
            var text = search.Text.Trim();
            if (text.Length == 0)
                return;

            var found = _services.Apps.Search(text, 6);
            foreach (var app in found)
            {
                var row = Ui.Columns("*", "auto");
                row.Margin = new Thickness(0, 4, 0, 0);
                row.Children.Add(Ui.Label(app.Name, 13).At(0, 0));
                var isPinned = _actions.IsAppPinned(app.ShellId);
                var add = Ui.ChipButton(isPinned ? Icons.Check : Icons.Add, isPinned ? "В полоске" : "Закрепить", () =>
                {
                    _actions.TogglePinnedApp(app);
                    ShowPinned();
                    ShowResults();
                });
                add.Tag = isPinned ? "on" : null;
                row.Children.Add(add.At(0, 1));
                results.Children.Add(row);
            }

            if (found.Count == 0)
                results.Children.Add(Ui.Label(_services.Apps.IsLoaded ? "Не найдено" : "Список программ ещё загружается…", 12.5, Ui.Faint).Margin(0, 6, 0, 0));
        }

        search.TextChanged += (_, _) => ShowResults();
        ShowPinned();
        _content.Children.Add(pinned);

        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(search);
        line.Children.Add(Ui.ChipButton(Icons.Folder, "Выбрать файл…", () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Программа или ярлык для полоски",
                Filter = "Программы и ярлыки|*.exe;*.lnk;*.bat;*.cmd;*.url|Все файлы|*.*"
            };
            if (dialog.ShowDialog(this) != true)
                return;

            var path = dialog.FileName;
            var name = System.IO.Path.GetFileNameWithoutExtension(path);
            try
            {
                var description = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
                if (!string.IsNullOrEmpty(description) && description.Length <= 40 && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    name = description;
            }
            catch (System.IO.IOException)
            {
            }

            if (!_actions.IsAppPinned(path))
                _actions.TogglePinnedApp(new Platform.Shell.AppEntry(name, path, false));
            ShowPinned();
        }).Margin(8, 0, 0, 0));
        _content.Children.Add(line);
        _content.Children.Add(results);
    }

    private void BuildMusic()
    {
        Group("Шейкер");
        Toggle("Волна под бит", "Нижняя кромка реагирует на удары в звуке компьютера. Работает с жидкой кромкой, когда выключено энергосбережение", () => _settings.BeatPulse, value => _settings.BeatPulse = value);
        SliderRow("Сила волны", "", 0.25, 1.5, () => _settings.BeatStrength, value => _settings.BeatStrength = value, value => $"{value:0%}");
        Group("Источники");
        Note("Остров показывает трек из любого плеера, который виден Windows (Spotify, браузеры, Яндекс Музыка, VLC…), а также из AIMP и Winamp напрямую.");

        Group("Текст песни");
        Toggle("Искать текст песни", "Источник — открытая база LRCLIB. Найденные тексты хранятся локально", () => _settings.LyricsEnabled, value => _settings.LyricsEnabled = value);
        SliderRow("Сдвиг текста", "Если строки загораются раньше или позже звука", -3000, 3000, () => _settings.LyricsOffsetMs, value => _settings.LyricsOffsetMs = (int)Math.Round(value / 100) * 100, value => $"{value / 1000:+0.0;-0.0;0} с");

        Group("Обложки");
        Toggle("Искать обложку в сети", "Когда плеер её не отдал. Используется каталог iTunes", () => _settings.OnlineCovers, value => _settings.OnlineCovers = value);
    }

    private void BuildChat()
    {
        Group("Встроенные приложения ИИ");
        Note("Gemini и DeepSeek работают прямо внутри острова как полноценные веб-приложения на базе Microsoft Edge WebView2 — без регистрации API-ключей и сложных настроек. Сессии входа и переписка хранятся локально на вашем компьютере.");

        ComboRow(
            "Чат по умолчанию",
            "Какой сервис открывать первым во вкладке «Чат»",
            [("gemini", "Google Gemini"), ("deepseek", "DeepSeek")],
            () => _settings.ChatService,
            value => _settings.ChatService = value);

        Group("Высота и удобство");
        Toggle(
            "Автоматически расти по высоте",
            "Пустой чат открывается компактно и плавно вырастает по мере развития диалога",
            () => _settings.ChatAutoGrow,
            value =>
            {
                _settings.ChatAutoGrow = value;
                if (value)
                    _settings.ChatHeight = 0;
            });

        var resetHeight = Ui.ChipButton(Icons.Refresh, "Сбросить ручную высоту чата", () =>
        {
            _settings.ChatHeight = 0;
            _settings.ChatAutoGrow = true;
            Commit();
            _services.Notify("Включён автоматический рост высоты чата", Icons.Check);
        });
        resetHeight.HorizontalAlignment = HorizontalAlignment.Left;
        _content.Children.Add(resetHeight.Margin(0, 4, 0, 4));

        Group("Локальные данные сессий");
        Note("Данные веб-сессий хранятся в папке профиля Island. Если нужно сменить аккаунт или очистить кэш встроенного браузера, вы можете очистить папку WebView2 при следующем запуске.");
        var openFolder = Ui.ChipButton(Icons.Folder, "Открыть папку локальных данных", () =>
        {
            var path = System.IO.Path.Combine(AppPaths.Data, "webview2");
            System.IO.Directory.CreateDirectory(path);
            IslandActions.OpenExternal(path);
        });
        openFolder.HorizontalAlignment = HorizontalAlignment.Left;
        _content.Children.Add(openFolder.Margin(0, 4, 0, 0));
    }

    private void BuildCapture()
    {
        Group("Снимки");
        var folder = Ui.Box("Изображения\\Island", _settings.CaptureFolder);
        folder.Width = 280;
        folder.TextChanged += (_, _) =>
        {
            _settings.CaptureFolder = folder.Text.Trim();
            Commit();
        };
        var choose = Ui.IconButton(Icons.Folder, () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Папка для снимков и записей" };
            if (dialog.ShowDialog(this) == true)
                folder.Text = dialog.FolderName;
        }, "Выбрать папку", 34, 14);
        var folderRow = new StackPanel { Orientation = Orientation.Horizontal };
        folderRow.Children.Add(folder);
        folderRow.Children.Add(choose.Margin(6, 0, 0, 0));
        Row("Папка", "Сюда сохраняются снимки и записи экрана", folderRow);
        Toggle("Открывать редактор после снимка", "Стрелки, рамки, текст, маркер и размытие. Снимок в любом случае сразу попадает в буфер", () => _settings.CaptureOpenEditor, value => _settings.CaptureOpenEditor = value);

        Group("Запись экрана");
        Toggle("Звук системы", "", () => _settings.RecordSystemAudio, value => _settings.RecordSystemAudio = value);
        Toggle("Микрофон", "", () => _settings.RecordMicrophone, value => _settings.RecordMicrophone = value);
        ComboRow("Кадров в секунду", "", [("15", "15"), ("24", "24"), ("30", "30"), ("60", "60")], () => _settings.RecordFps.ToString(), value => _settings.RecordFps = int.Parse(value));
        Toggle("Не показывать остров на записи", "", () => _settings.RecordHideIsland, value => _settings.RecordHideIsland = value);
        Note("Запись идёт в MP4 (H.264 + AAC) средствами Windows. Остановить её можно той же кнопкой, из шапки панели или из меню в трее.");
    }

    private void BuildData()
    {
        Group("Погода");
        TextRow("Город", "Пусто — погода не запрашивается. Данные Open-Meteo", () => _settings.WeatherPlace, value =>
        {
            _settings.WeatherPlace = value;
            _ = RefreshWeatherSoon();
        }, "Москва", 240);
        Toggle("Градусы Фаренгейта", "", () => _settings.WeatherFahrenheit, value =>
        {
            _settings.WeatherFahrenheit = value;
            _ = RefreshWeatherSoon();
        });

        Group("Буфер обмена");
        Toggle("Вести историю буфера", "Текст и картинки. Записи менеджеров паролей в историю не попадают", () => _settings.ClipboardHistory, value => _settings.ClipboardHistory = value);
        SliderRow("Сколько записей хранить", "Закреплённые не считаются", 50, 1000, () => _settings.ClipboardLimit, value => _settings.ClipboardLimit = (int)Math.Round(value / 50) * 50, value => $"{value:0}");
        var clear = Ui.ChipButton(Icons.Delete, "Очистить историю", () =>
        {
            _services.Clips.Clear();
            _services.Notify("История буфера очищена", Icons.Delete, "info");
        });
        clear.HorizontalAlignment = HorizontalAlignment.Left;
        clear.Margin = new Thickness(0, 6, 0, 0);
        _content.Children.Add(clear);

        Group("Перенос на другой компьютер");
        Note("ZIP-архив содержит заметки, шаблоны, горячие клавиши и оформление панели. Импорт объединяет записи и применяет настройки из архива.");
        var history = new CheckBox { Content = "Включить историю буфера при переносе", Foreground = Ui.Text, Margin = new Thickness(0, 4, 0, 10) };
        _content.Children.Add(history);
        var transfer = new StackPanel { Orientation = Orientation.Horizontal };
        transfer.Children.Add(Ui.ChipButton(Icons.Save, "Экспорт", () => TransferProfile(true, history.IsChecked == true)).Margin(0, 0, 8, 0));
        transfer.Children.Add(Ui.ChipButton(Icons.Folder, "Импорт", () => TransferProfile(false, history.IsChecked == true)));
        _content.Children.Add(transfer);
    }

    private async void TransferProfile(bool export, bool history)
    {
        FileDialog dialog = export
            ? new SaveFileDialog { FileName = $"Island-{DateTime.Today:yyyy-MM-dd}.zip", DefaultExt = ".zip" }
            : new OpenFileDialog();
        dialog.Filter = "Профиль Island (*.zip)|*.zip";
        if (dialog.ShowDialog(this) != true)
            return;

        _save.Stop();
        _services.Settings.Save();
        IsEnabled = false;
        var path = dialog.FileName;
        var db = _services.Database.Path;
        try
        {
            if (export)
                await Task.Run(() => ProfileArchive.Export(path, db, _settings, history));
            else
            {
                await Task.Run(() => ProfileArchive.Import(path, db, history));
                ProfileArchive.ApplyPending(_services.Database, _services.Settings);
            }
            _services.Notify(export ? "Профиль сохранён" : "Данные импортированы");
        }
        catch (Exception ex)
        {
            App.Log(ex);
            MessageBox.Show(this, ex.Message, "Перенос профиля", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private void BuildExtras()
    {
        Group("Быстрые действия");
        var hotkeys = Ui.ChipButton(Icons.Keyboard, "Горячие клавиши для всех действий…", () => ShowSection("hotkeys"));
        hotkeys.HorizontalAlignment = HorizontalAlignment.Left;
        _content.Children.Add(hotkeys.Margin(0, 0, 0, 10));
        Toggle("Громкость колесом мыши", "Покрутите колесо над пилюлей или шапкой панели", () => _settings.WheelVolume, value => _settings.WheelVolume = value);
        Toggle("Жесты мышью", "Зажмите кнопку и проведите. По шапке панели: влево и вправо — соседняя вкладка, вниз — чат, вверх — свернуть. По пилюле (в режиме «по щелчку»): влево и вправо — трек, вниз — чат", () => _settings.Gestures, value => _settings.Gestures = value);

        Group("Вид и поведение");
        Toggle("Стекло", "Полупрозрачный остров с размытием того, что под ним. Тень в этом режиме не рисуется", () => _settings.GlassMode, value => _settings.GlassMode = value);
        Toggle("Не беспокоить", "Остров молчит об уведомлениях Windows и подсказках, в пилюле остаётся только время. Таймеры, события и ответы на ваши действия показываются", () => _settings.FocusMode, value => _settings.FocusMode = value);
        Toggle("Загрузка системы в пилюле", "Процессор и память рядом со временем", () => _settings.PillShowStats, value => _settings.PillShowStats = value);
        ComboRow("Энергосбережение", "Остров реже рисует кадры, не колышет кромку и не пульсирует под музыку", [("auto", "От батареи"), ("on", "Всегда"), ("off", "Никогда")], () => _settings.PowerSaver, value => _settings.PowerSaver = value);
        Toggle("Кто использует микрофон и камеру", "Остров называет программу, которая их включила, и показывает её в шапке панели", () => _settings.MicAppNames, value => _settings.MicAppNames = value);

        Group("Батарея и сон");
        Toggle("Сообщать о батарее", "Мало заряда, подключена зарядка, батарея зарядилась. О низком заряде остров скажет и в режиме «Не беспокоить»", () => _settings.BatteryAlerts, value => _settings.BatteryAlerts = value);
        SliderRow("Мало заряда", "При каком заряде предупреждать. На 10% остров предупредит ещё раз", 15, 50, () => _settings.BatteryLowLevel, value => _settings.BatteryLowLevel = (int)Math.Round(value / 5) * 5, value => $"{value:0}%");
        SliderRow("Батарея заряжена", "Поставьте 80%, чтобы снимать ноутбук с зарядки раньше и беречь батарею", 60, 100, () => _settings.BatteryChargedLevel, value => _settings.BatteryChargedLevel = (int)Math.Round(value / 5) * 5, value => $"{value:0}%");
        Toggle("«Не спать» держит включённым и экран", "Выключите, если экран может гаснуть, а компьютер должен работать: загрузка, рендер, копирование", () => _settings.AwakeKeepDisplay, value => _settings.AwakeKeepDisplay = value);
        Note("Режим «Не спать» включается кнопкой в сетке инструментов, из трея, горячей клавишей или командой «не спать 2 часа».");

        Group("Перерывы для глаз");
        Toggle("Напоминать о перерыве", "После долгой работы без пауз остров предложит 20 секунд посмотреть вдаль. Если вы сами отошли от компьютера, отсчёт начнётся заново", () => _settings.EyeBreaks, value => _settings.EyeBreaks = value);
        SliderRow("Напоминать через", "Сколько работать без перерыва", 10, 60, () => _settings.EyeBreakMinutes, value => _settings.EyeBreakMinutes = (int)Math.Round(value / 5) * 5, value => $"{value:0} мин");

        Group("Помодоро");
        SliderRow("Работа", "", 5, 90, () => _settings.PomodoroWork, value => _settings.PomodoroWork = (int)Math.Round(value), value => $"{value:0} мин");
        SliderRow("Короткий перерыв", "", 1, 30, () => _settings.PomodoroShortBreak, value => _settings.PomodoroShortBreak = (int)Math.Round(value), value => $"{value:0} мин");
        SliderRow("Длинный перерыв", "", 5, 60, () => _settings.PomodoroLongBreak, value => _settings.PomodoroLongBreak = (int)Math.Round(value), value => $"{value:0} мин");
        SliderRow("Длинный перерыв после", "Сколько рабочих отрезков в цикле", 2, 8, () => _settings.PomodoroRounds, value => _settings.PomodoroRounds = (int)Math.Round(value), value => $"{value:0}");

        Group("Командная строка");
        var clearHistory = Ui.ChipButton(Icons.Delete, "Очистить историю запросов", _actions.ClearCommandHistory);
        clearHistory.HorizontalAlignment = HorizontalAlignment.Left;
        _content.Children.Add(clearHistory.Margin(0, 0, 0, 4));
        Note("Alt+Пробел, затем Ctrl+↑ и Ctrl+↓ — прошлые запросы. Пустая строка показывает последние из них.");
        TextRow("Основная валюта", "Сумма без указанной цели («100 usd», «50 евро») пересчитывается в неё. Код из трёх букв. Курсы — open.er-api.com", () => _settings.HomeCurrency, value => _settings.HomeCurrency = value.Trim().ToUpperInvariant(), "RUB", 90);

        Group("Перевод и ИИ");
        var languages = Platform.Translate.Translator.Languages.Select(language => (language.Code, language.Name)).ToArray();
        ComboRow("Переводить на", "Текст на этом языке переводится на запасной", languages, () => _settings.TranslateTo, value => _settings.TranslateTo = value);
        ComboRow("Запасной язык", "", languages, () => _settings.TranslateAlt, value => _settings.TranslateAlt = value);
        Toggle("Предлагать действия ИИ после копирования", "Скопировали текст — остров предложит перевести, исправить или сократить его", () => _settings.ClipboardAiHint, value => _settings.ClipboardAiHint = value);
        Note("Перевод идёт через Google Translate, запасной путь — MyMemory: переводимый текст отправляется этим сервисам. «Исправить», «сократить» и «объяснить» уходят вопросом во встроенный чат.");

        Group("Календарь");
        TextRow("Адрес календаря (iCal)", "Google Календарь: Настройки календаря → «Закрытый адрес в формате iCal». Несколько адресов — через пробел", () => _settings.CalendarFeeds, value => _settings.CalendarFeeds = value, "https://calendar.google.com/calendar/ical/…/basic.ics", 320);
        Toggle("Ближайшее событие в пилюле", "Когда до события меньше часа. За десять минут остров напомнит о нём", () => _settings.PillShowNextEvent, value => _settings.PillShowNextEvent = value);

        Group("Загрузки");
        Toggle("Загрузки Steam", "Ход загрузки и обновления игр в пилюле", () => _settings.WatchSteam, value => _settings.WatchSteam = value);
        TextRow("qBittorrent", "Адрес веб-интерфейса. В qBittorrent включите веб-интерфейс и «Пропускать аутентификацию для localhost». Пусто — не отслеживать", () => _settings.TorrentAddress, value => _settings.TorrentAddress = value, "http://localhost:8080", 240);
        Note("Загрузки из браузера остров видит сам — по растущим файлам в папке «Загрузки».");
    }

    // ── Горячие клавиши ──────────────────────────────────────────────────────

    private string? _capturing;
    private Button? _captureButton;

    private void BuildHotkeys()
    {
        Toggle("Быстрые сочетания", "Выключите, чтобы не отбирать клавиши у других программ. Командная строка и выход работают всегда", () => _settings.QuickHotkeys, value => _settings.QuickHotkeys = value);
        Note("Щёлкните по сочетанию и нажмите новое. Нужен Ctrl, Alt или Win; клавиши F1–F24 и мультимедийные можно и без них. Esc — отмена, Backspace — убрать сочетание. Если сочетание уже занято другим действием, оно переедет сюда.");

        foreach (var group in Hotkeys.Actions.GroupBy(action => action.Group))
        {
            Group(group.Key);
            foreach (var action in group)
                HotkeyRow(action);
        }

        var reset = Ui.ChipButton(Icons.Refresh, "Вернуть стандартные сочетания", () =>
        {
            _settings.Hotkeys = IslandSettings.DefaultHotkeys();
            Commit();
            ShowSection("hotkeys");
        });
        reset.HorizontalAlignment = HorizontalAlignment.Left;
        _content.Children.Add(reset.Margin(0, 14, 0, 0));
    }

    private void HotkeyRow(HotkeyAction action)
    {
        var button = new Button { Style = Ui.Style("IslandChipButton"), MinWidth = 170, Padding = new Thickness(12, 7, 12, 7) };
        ShowCombo(button, action.Id);
        button.Click += (_, _) => BeginCapture(action.Id, button);
        var clear = Ui.IconButton(Icons.Close, () =>
        {
            EndCapture();
            _settings.Hotkeys.Remove(action.Id);
            Commit();
            ShowCombo(button, action.Id);
        }, "Убрать сочетание", 28, 10);
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(button);
        line.Children.Add(clear.Margin(6, 0, 0, 0));
        Row(action.Title, action.AlwaysOn ? "Работает всегда" : "", line);
    }

    private void ShowCombo(Button button, string id)
    {
        var combo = _settings.Hotkeys.TryGetValue(id, out var value) ? value : "";
        button.Tag = null;
        button.Content = string.IsNullOrWhiteSpace(combo)
            ? Ui.Label("Не назначено", 12.5, Ui.Faint)
            : Ui.Label(Hotkeys.Format(combo), 12.5, weight: FontWeights.Medium);
    }

    private void BeginCapture(string id, Button button)
    {
        EndCapture();
        _capturing = id;
        _captureButton = button;
        button.Tag = "on";
        button.Content = Ui.Label("Нажмите сочетание…", 12.5, Brushes.White);
        _actions.SuspendHotkeys(true);
        Activate();
        Keyboard.Focus(this);
    }

    private void EndCapture()
    {
        if (_capturing is null)
            return;

        var id = _capturing;
        var button = _captureButton;
        _capturing = null;
        _captureButton = null;
        if (button is not null)
            ShowCombo(button, id);
        _actions.SuspendHotkeys(false);
    }

    private void OnCaptureKey(object sender, KeyEventArgs e)
    {
        if (_capturing is not { } id)
            return;

        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        if (key == Key.Escape && modifiers == ModifierKeys.None)
        {
            EndCapture();
            return;
        }

        if (key is Key.Back or Key.Delete && modifiers == ModifierKeys.None)
        {
            _settings.Hotkeys.Remove(id);
            Commit();
            EndCapture();
            return;
        }

        // Пока зажаты только модификаторы — ждём основную клавишу.
        var combo = Hotkeys.FromKeys(key, modifiers);
        if (combo is null)
            return;

        string? moved = null;
        foreach (var (other, value) in _settings.Hotkeys.ToList())
        {
            if (other != id && string.Equals(value, combo, StringComparison.OrdinalIgnoreCase))
            {
                _settings.Hotkeys.Remove(other);
                moved = Hotkeys.Find(other)?.Title ?? other;
            }
        }

        _settings.Hotkeys[id] = combo;
        Commit();
        EndCapture();
        if (moved is not null)
        {
            _services.Notify(new ToastInfo($"{Hotkeys.Format(combo)} снято с «{moved}»", Icons.Keyboard, "info", 3));
            ShowSection("hotkeys");
        }
    }

    private void BuildUpdates()
    {
        Group("Обновления");
        Toggle("Обновляться автоматически", "Новая версия скачивается в фоне и ставится при перезапуске", () => _settings.AutoUpdate, value => _settings.AutoUpdate = value);
        TextRow("Источник", "Репозиторий GitHub «владелец/имя» либо адрес манифеста по HTTPS", () => _settings.UpdateFeed, value => _settings.UpdateFeed = value, "owner/island", 320);

        var status = Ui.Wrapped("", 12.5, Ui.Muted);
        var check = Ui.ChipButton(Icons.Refresh, "Проверить сейчас", () => { });
        check.HorizontalAlignment = HorizontalAlignment.Left;
        check.Click += async (_, _) =>
        {
            if (_services.UpdateReady)
            {
                _services.ApplyUpdate();
                return;
            }

            _save.Stop();
            _services.Settings.Save();
            status.Text = "Проверяю…";
            status.Text = await _services.CheckUpdateAsync(announce: false);
        };
        _content.Children.Add(check.Margin(0, 8, 0, 8));
        _content.Children.Add(status);
        Note($"Установлена версия {UpdateService.CurrentVersion.ToString(3)}. Пакет обновления сверяется по SHA-256, а подписанный манифест — ещё и по подписи разработчика.");
    }

    private async Task RefreshWeatherSoon()
    {
        await Task.Delay(900);
        await _services.RefreshWeatherAsync();
    }

    // ── Строительные блоки ───────────────────────────────────────────────────

    private void Group(string title)
    {
        _content.Children.Add(Ui.Label(title.ToUpperInvariant(), 11, Ui.Faint, FontWeights.SemiBold).Margin(0, _content.Children.Count > 1 ? 20 : 0, 0, 8));
    }

    private void Note(string text)
    {
        _content.Children.Add(Ui.Wrapped(text, 12.5, Ui.Muted).Margin(0, 0, 0, 8));
    }

    private void Row(string label, string description, FrameworkElement control)
    {
        var row = Ui.Columns("*", "auto");
        row.Margin = new Thickness(0, 0, 0, 10);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        text.Children.Add(Ui.Label(label, 13.5));
        if (description.Length > 0)
            text.Children.Add(Ui.Wrapped(description, 11.5, Ui.Faint).Margin(0, 2, 0, 0));
        row.Children.Add(text.At(0, 0));
        control.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(control.At(0, 1));
        _content.Children.Add(row);
    }

    private void Toggle(string label, string description, Func<bool> get, Action<bool> set)
    {
        var box = new CheckBox { Style = Ui.Style("IslandSwitch"), IsChecked = get() };
        box.Checked += (_, _) =>
        {
            set(true);
            Commit();
        };
        box.Unchecked += (_, _) =>
        {
            set(false);
            Commit();
        };
        Row(label, description, box);
    }

    private void TextRow(string label, string description, Func<string> get, Action<string> set, string placeholder, double width)
    {
        var box = Ui.Box(placeholder, get());
        box.Width = width;
        box.TextChanged += (_, _) =>
        {
            set(box.Text.Trim());
            Commit();
        };
        Row(label, description, box);
    }

    private void SliderRow(string label, string description, double min, double max, Func<double> get, Action<double> set, Func<double, string> format)
    {
        var value = Ui.Label(format(get()), 12.5, Ui.Muted);
        value.MinWidth = 62;
        value.TextAlignment = TextAlignment.Right;
        var slider = new Slider { Style = Ui.Style("IslandSlider"), Minimum = min, Maximum = max, Value = get(), Width = 200 };
        slider.ValueChanged += (_, args) =>
        {
            set(args.NewValue);
            value.Text = format(get());
            Commit();
        };
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(slider);
        line.Children.Add(value);
        Row(label, description, line);
    }

    private void ComboRow(string label, string description, (string Value, string Title)[] items, Func<string> get, Action<string> set)
    {
        var combo = Combo(items, get(), value =>
        {
            set(value);
            Commit();
        });
        combo.Width = 220;
        Row(label, description, combo);
    }

    private static ComboBox Combo((string Value, string Title)[] items, string current, Action<string> changed)
    {
        var combo = new ComboBox { Style = Ui.Style("IslandCombo"), MaxDropDownHeight = 320 };
        foreach (var (value, title) in items)
        {
            var item = new ComboBoxItem { Content = title, Tag = value };
            combo.Items.Add(item);
            if (value == current)
                combo.SelectedItem = item;
        }

        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is ComboBoxItem { Tag: string value })
                changed(value);
        };
        return combo;
    }

    private void ColorRow(string label, string description, Func<string> get, Action<string> set, params string[] presets)
    {
        var hex = Ui.Box("#RRGGBB", get());
        hex.Width = 100;
        hex.FontSize = 12.5;
        hex.Padding = new Thickness(8, 7, 6, 7);
        hex.FontFamily = Ui.MonoFont;
        var swatches = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var marks = new List<Border>();

        void Mark()
        {
            var current = Ui.ParseColor(get(), Colors.Transparent);
            foreach (var mark in marks)
                mark.BorderBrush = Ui.ParseColor((string)mark.Tag, Colors.Black) == current ? Ui.Text : Ui.Stroke;
        }

        foreach (var preset in presets)
        {
            var swatch = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(Ui.ParseColor(preset, Colors.Black)),
                BorderThickness = new Thickness(2),
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.Hand,
                Tag = preset
            };
            swatch.MouseLeftButtonDown += (_, _) => hex.Text = preset;
            marks.Add(swatch);
            swatches.Children.Add(swatch);
        }

        hex.TextChanged += (_, _) =>
        {
            var text = hex.Text.Trim();
            if (text.Length is not (4 or 7) || !text.StartsWith('#') || Ui.ParseColor(text, Colors.Transparent) == Colors.Transparent)
                return;

            set(text.ToUpperInvariant());
            Mark();
            Commit();
        };
        Mark();
        swatches.Children.Add(hex.Margin(4, 0, 0, 0));
        Row(label, description, swatches);
    }
}
