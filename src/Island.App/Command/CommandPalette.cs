using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Island.App.Controls;
using Island.App.Host;
using Island.App.Overlay;
using Island.Core.Commands;
using Island.Core.Text;
using Island.Platform.Capture;
using Island.Platform.Shell;
using Island.Platform.Storage;

namespace Island.App.Command;

/// <summary>
/// Командная строка (Alt+Пробел): запуск приложений, калькулятор, таймеры и напоминания,
/// инструменты острова, поиск по файлам, заметкам и буферу, вопрос к ИИ.
/// Стрелки выбирают строку, Enter выполняет, Esc закрывает.
/// </summary>
internal sealed class CommandPalette : Window
{
    private const double PaletteWidth = 660;

    private static readonly Dictionary<string, ImageSource?> IconCache = [];

    private readonly IslandServices _services;
    private readonly IslandWindow _island;
    private readonly IslandActions _actions;
    private readonly TextBox _input = new();
    private readonly StackPanel _list = new() { Margin = new Thickness(6, 0, 6, 6) };
    private readonly TextBlock _footer = Ui.Label("", 11.5, Ui.Faint);
    private readonly Border _card;
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly List<Result> _results = [];
    private int _selected;
    private int _fileSearch;
    private int _fileSlot;
    private string _foundFor = "";
    private IReadOnlyList<string> _foundFiles = [];
    private IntPtr _previous;
    private readonly List<string> _history;
    private int _historyIndex = -1;
    private string _ratesTriedFor = "";
    private IReadOnlyList<OpenWindow>? _windows;
    private long _windowsAt;

    private const string HistoryKey = "palette.history";
    private const int HistoryLimit = 25;

    public CommandPalette(IslandServices services, IslandWindow island, IslandActions actions)
    {
        _services = services;
        _island = island;
        _actions = actions;
        _history = LoadHistory();

        Title = "Island — команда";
        Width = PaletteWidth + 60;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = Ui.TextFont;

        _input.FontSize = 19;
        _input.FontFamily = Ui.DisplayFont;
        _input.Background = Brushes.Transparent;
        _input.Foreground = Ui.Text;
        _input.CaretBrush = Ui.Text;
        _input.SelectionBrush = Ui.Accent;
        _input.BorderThickness = new Thickness(0);
        _input.VerticalContentAlignment = VerticalAlignment.Center;
        _input.TextChanged += (_, _) => Refresh();
        _input.PreviewKeyDown += OnKey;

        var hint = Ui.Label("Приложение, пример, «таймер 5 мин» или вопрос", 19, Ui.Faint);
        hint.FontFamily = Ui.DisplayFont;
        hint.IsHitTestVisible = false;
        _input.TextChanged += (_, _) => hint.Visibility = _input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var top = Ui.Columns("auto", "*");
        top.Margin = new Thickness(18, 14, 18, 12);
        top.Children.Add(Ui.Icon(Icons.Search, 17, Ui.Muted).Margin(0, 2, 13, 0).At(0, 0));
        top.Children.Add(hint.Margin(2, 0, 0, 0).At(0, 1));
        top.Children.Add(_input.At(0, 1));

        var body = new StackPanel();
        body.Children.Add(top);
        body.Children.Add(new Border { Height = 1, Background = Ui.Stroke });
        body.Children.Add(_list.Margin(6, 6, 6, 4));
        body.Children.Add(new Border { Child = _footer, Padding = new Thickness(18, 2, 18, 10) });

        _card = new Border
        {
            Child = body,
            Width = PaletteWidth,
            Background = Ui.WindowBack,
            BorderBrush = Ui.SurfaceStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(20),
            Margin = new Thickness(30, 16, 30, 40),
            RenderTransform = _scale,
            RenderTransformOrigin = new Point(0.5, 0),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 34, ShadowDepth = 10, Direction = 270, Opacity = 0.55 }
        };
        Content = _card;
        ShowActivated = !App.Offscreen;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
                Release();
        };
        Deactivated += (_, _) =>
        {
            if (!App.Offscreen)
                Hide();
        };
    }

    /// <summary>Сбрасывает кэш значков приложений и файлов.</summary>
    internal static void ReleaseIcons() => IconCache.Clear();

    /// <summary>Закрытая строка не держит ни результатов, ни их значков, ни списка окон.</summary>
    private void Release()
    {
        _fileSearch++;
        _results.Clear();
        _list.Children.Clear();
        _foundFiles = [];
        _foundFor = "";
        _windows = null;
    }

    /// <summary>Открытые окна. Список снимается раз в две секунды, а не на каждую набранную букву.</summary>
    private IReadOnlyList<OpenWindow> Windows()
    {
        var now = Environment.TickCount64;
        if (_windows is null || now - _windowsAt > 2000)
        {
            _windows = OpenWindows.List();
            _windowsAt = now;
        }

        return _windows;
    }

    public void Open(string? text)
    {
        // Окно, где работал пользователь: туда вставляются шаблоны текста.
        var foreground = ForegroundTracker.Current();
        if (foreground != new WindowInteropHelper(this).Handle && foreground != _island.Hwnd)
            _previous = foreground;

        _historyIndex = -1;
        _input.Text = text ?? "";
        _input.CaretIndex = _input.Text.Length;
        Refresh();
        if (App.Offscreen)
        {
            Left = -20000;
            Top = 0;
            Show();
            return;
        }

        Show();

        // Палитра появляется на мониторе с курсором, в верхней трети экрана.
        var monitor = ScreenCapture.MonitorAtCursor();
        var handle = new WindowInteropHelper(this).Handle;
        var x = monitor.Left + (monitor.Width - (int)(Width * monitor.Scale)) / 2;
        var y = monitor.Top + (int)(monitor.Height * 0.2);
        WindowChrome.MoveTo(handle, x, y);

        Activate();
        _input.Focus();
        Keyboard.Focus(_input);

        _card.Opacity = 0;
        _card.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(140)));
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.97, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = Ui.EaseOut });
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.97, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = Ui.EaseOut });
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Hide();
                break;
            case Key.Up when Keyboard.Modifiers == ModifierKeys.Control:
                StepHistory(1);
                break;
            case Key.Down when Keyboard.Modifiers == ModifierKeys.Control:
                StepHistory(-1);
                break;
            case Key.Down:
                Select(_selected + 1);
                break;
            case Key.Up:
                Select(_selected - 1);
                break;
            case Key.Enter:
                Execute(_selected);
                break;
            case Key.P when Keyboard.Modifiers == ModifierKeys.Control:
                if (_selected >= 0 && _selected < _results.Count && _results[_selected].App is { } app)
                {
                    _actions.TogglePinnedApp(app);
                    var selected = _selected;
                    Refresh();
                    Select(selected);
                }

                break;
            default:
                return;
        }

        e.Handled = true;
    }

    // ── Результаты ───────────────────────────────────────────────────────────

    private void Refresh()
    {
        _results.Clear();
        var text = _input.Text.Trim();
        var parsed = CommandParser.Parse(text);
        switch (parsed.Kind)
        {
            case ParsedKind.Empty:
                AddSuggestions();
                _footer.Text = _history.Count > 0
                    ? "↑↓ — выбор   ·   Enter — выполнить   ·   Ctrl+↑ — прошлые запросы   ·   Esc — закрыть"
                    : "↑↓ — выбор   ·   Enter — выполнить   ·   Esc — закрыть";
                break;

            case ParsedKind.Calculate:
                _results.Add(new Result("= " + parsed.Text, "Enter — скопировать результат", Icons.Calculator, () =>
                {
                    _services.CopyText(parsed.Text);
                    _services.Notify($"Скопировано: {parsed.Text}", Icons.Calculator);
                }));
                _footer.Text = "Поддерживаются + − × ÷ ^ %, скобки, sqrt, sin, cos, ln, pi";
                break;

            case ParsedKind.Timer:
                _results.Add(new Result($"Таймер на {ReminderStore.Format(parsed.Delay)}", parsed.Text, Icons.Timer, () =>
                {
                    _services.Reminders.Add(parsed.Delay, parsed.Text);
                    _services.Notify($"Таймер запущен: {parsed.Text}", Icons.Timer, "info");
                }));
                _footer.Text = "Примеры: таймер 5 мин чай · 90 сек · timer 1:30";
                break;

            case ParsedKind.Reminder:
                var when = parsed.Due.Date == DateTime.Today ? $"сегодня в {parsed.Due:HH:mm}" : parsed.Due.ToString("d MMMM в HH:mm", CultureInfo.GetCultureInfo("ru-RU"));
                _results.Add(new Result($"Напомнить {when}", parsed.Text, Icons.Bell, () =>
                {
                    _services.Reminders.AddAt(parsed.Due, parsed.Text);
                    _services.Notify($"Напомню {when}", Icons.Bell, "info");
                }));
                _footer.Text = "Примеры: напомни в 18:30 позвонить · напомни завтра в 9 зарядка";
                break;

            case ParsedKind.Convert when parsed.Conversion is { } conversion:
                AddConversion(text, conversion, parsed.Text);
                _footer.Text = "Примеры: 5 км в мили · 72 f в c · 2 гб в мб · 100 usd в rub · 50 евро";
                break;

            case ParsedKind.Generate:
                AddGenerated(parsed);
                // «пароль» может быть и поиском по заметкам и буферу — остальное показываем ниже.
                AddMatches(text);
                _footer.Text = "Примеры: пароль · пароль 24 · uuid   ·   в историю буфера пароль не попадает";
                break;

            case ParsedKind.Awake:
                AddAwake(parsed.Delay);
                _footer.Text = "Примеры: не спать · не спать 2 часа · awake 45 мин";
                break;

            default:
                AddAnswers(text);
                AddMatches(text);
                _footer.Text = !_services.Apps.IsLoaded
                    ? "Список приложений ещё загружается…"
                    : _results.Any(result => result.App is not null)
                        ? "↑↓ — выбор   ·   Enter — выполнить   ·   Ctrl+P — закрепить программу в полоске"
                        : "↑↓ — выбор   ·   Enter — выполнить";
                break;
        }

        Rebuild();
    }

    private void AddSuggestions()
    {
        // Недавние запросы: Enter подставляет запрос в строку, второй Enter выполняет.
        foreach (var query in _history.Take(4))
        {
            _results.Add(new Result(query, "Недавний запрос — Enter подставит его в строку", Icons.History, () =>
            {
                _input.Text = query;
                _input.CaretIndex = query.Length;
            }, KeepOpen: true));
        }

        foreach (var id in new[] { "region", "ocr", "record", "picker", "plain" })
        {
            if (IslandActions.Catalog.FirstOrDefault(tool => tool.Id == id) is { } tool)
                _results.Add(new Result(tool.Title, tool.Hint, tool.Glyph, () => _actions.Run(tool.Id)));
        }

        _results.Add(new Result("Буфер обмена", "История скопированного", Icons.Clipboard, () => _island.OpenPinned("clipboard")));
        _results.Add(new Result("Настройки", "Внешний вид, чат, запись, обновления", Icons.Settings, _actions.OpenSettings));
    }

    // ── Пересчёт, генератор, «Не спать» ──────────────────────────────────────

    private void AddConversion(string text, ConversionRequest conversion, string ready)
    {
        if (!conversion.IsCurrency)
        {
            AddAnswer($"{conversion.Source} = {ready}", "Enter — скопировать результат", Icons.Swap, UnitConverter.Format(conversion.Result, grouped: false));
            return;
        }

        var rates = _services.Currency;
        if (rates.TryConvert(conversion.Amount, conversion.From.Label, conversion.To.Label, out var value))
        {
            var updated = rates.Updated is { } time ? time.ToLocalTime().ToString("d MMMM, HH:mm", CultureInfo.GetCultureInfo("ru-RU")) : "";
            AddAnswer($"{conversion.Source} = {conversion.Target(value)}", $"Курс на {updated} · Enter — скопировать", Icons.Swap, UnitConverter.Format(value, grouped: false));
            if (!rates.IsFresh && _ratesTriedFor != text)
                _ = LoadRatesAsync(text);
            return;
        }

        // Курсов ещё нет или такой валюты в таблице нет: один раз идём в сеть, потом говорим как есть.
        if (_ratesTriedFor == text)
        {
            var missing = rates.Updated is null ? "Курсы не загрузились — проверьте сеть" : $"Нет курса для пары {conversion.From.Label} → {conversion.To.Label}";
            _results.Add(new Result(missing, "Enter — попробовать ещё раз", Icons.Warning, () =>
            {
                _ratesTriedFor = "";
                Refresh();
            }, KeepOpen: true));
            return;
        }

        _results.Add(new Result($"{conversion.Source} → {conversion.To.Label}", "Загружаю курс…", Icons.Swap, () => { }, KeepOpen: true));
        _ = LoadRatesAsync(text);
    }

    private async Task LoadRatesAsync(string text)
    {
        _ratesTriedFor = text;
        try
        {
            await _services.Currency.EnsureAsync();
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }

        if (IsVisible && _input.Text.Trim() == text)
            Refresh();
    }

    private void AddAnswer(string title, string subtitle, string glyph, string copy, string? swatch = null)
    {
        _results.Add(new Result(title, subtitle, glyph, () =>
        {
            _services.CopyText(copy);
            _services.Notify($"Скопировано: {copy}", glyph);
        }, Swatch: swatch));
    }

    // ── Мгновенные ответы ────────────────────────────────────────────────────

    /// <summary>Строки, которые идут выше приложений: на такой запрос ждут именно ответа.</summary>
    private void AddAnswers(string text)
    {
        foreach (var answer in QuickAnswers.Find(text, DateTime.Now))
        {
            var glyph = answer.Icon switch
            {
                "calendar" => Icons.Calendar,
                "clock" => Icons.Clock,
                "color" => Icons.Color,
                "number" => Icons.Calculator,
                _ => Icons.Sparkle
            };
            AddAnswer(answer.Title, answer.Subtitle.Length > 0 ? answer.Subtitle : "Enter — скопировать", glyph, answer.Copy, answer.Color);
        }

        AddTextTools(text, exact: true);

        if (text.ToLowerInvariant() is "ip" or "айпи" or "мой ip" or "my ip" or "ip адрес" or "ip-адрес")
        {
            foreach (var (address, adapter) in LocalMachine.Addresses())
                AddAnswer(address, $"Адрес в локальной сети · {adapter}", Icons.Globe, address);
        }

        foreach (var head in new[] { "заметка ", "запиши ", "note " })
        {
            if (!text.StartsWith(head, StringComparison.CurrentCultureIgnoreCase) || text.Length < head.Length + 2)
                continue;

            var body = text[head.Length..].Trim();
            body = char.ToUpper(body[0], CultureInfo.CurrentCulture) + body[1..];
            _results.Add(new Result($"Сохранить заметку: «{Short(body)}»", "Появится в разделе «Заметки»", Icons.Note, () =>
            {
                _services.Notes.Save(null, body.Length > 40 ? body[..40] : body, body);
                _services.Notify(new ToastInfo("Заметка сохранена", Icons.Note, "ok", 2.4, () => _island.OpenPinned("notes")));
            }));
            break;
        }

        foreach (var head in new[] { "завершить ", "убить ", "kill " })
        {
            if (!text.StartsWith(head, StringComparison.CurrentCultureIgnoreCase))
                continue;

            var name = text[head.Length..].Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name[..^4];
            if (name.Length < 2)
                break;

            foreach (var app in ProcessControl.Find(name))
            {
                var detail = $"{QuickAnswers.Plural(app.Count, "процесс", "процесса", "процессов")} · {app.Bytes / 1048576.0:0} МБ · несохранённое в программе пропадёт";
                _results.Add(new Result($"Завершить {app.Name}", detail, Icons.Close, () =>
                {
                    var killed = ProcessControl.Kill(app.Name);
                    _services.Notify(killed > 0 ? $"{app.Name} завершена" : $"Не удалось завершить {app.Name}", Icons.Close, killed > 0 ? "ok" : "warn");
                }));
            }

            break;
        }
    }

    /// <param name="exact">Истина — команда набрана целиком или с текстом; ложь — только её начало.</param>
    private void AddTextTools(string text, bool exact)
    {
        string? clipboard = null;
        var asked = false;
        foreach (var (tool, argument) in TextTools.Match(text))
        {
            var whole = argument is not null || tool.Keys.Any(key => key.Equals(text, StringComparison.OrdinalIgnoreCase));
            if (whole != exact)
                continue;

            if (argument is null && !asked)
            {
                clipboard = IslandServices.ClipboardText();
                asked = true;
            }

            var source = argument ?? clipboard;
            var origin = argument is null ? "текст из буфера" : "текст из строки";
            if (string.IsNullOrEmpty(source))
            {
                _results.Add(new Result(tool.Title, $"В буфере нет текста — скопируйте его или допишите после команды: «{tool.Keys[^1]} текст»", Icons.PlainText, () => { }, KeepOpen: true));
                continue;
            }

            var output = source.Length > 1_000_000 ? null : TextTools.Apply(tool.Id, source);
            if (output is null)
            {
                _results.Add(new Result(tool.Title, $"К этому тексту не подходит ({origin})", Icons.PlainText, () => { }, KeepOpen: true));
                continue;
            }

            var preview = output.ReplaceLineEndings(" ");
            _results.Add(new Result(preview.Length > 64 ? preview[..64] + "…" : preview, $"{tool.Title} · {origin} · Enter — скопировать", Icons.PlainText, () =>
            {
                _services.CopyText(output);
                _services.Notify("Скопировано", Icons.Copy);
            }));
        }
    }

    private void AddGenerated(ParsedCommand parsed)
    {
        if (parsed.Text == "uuid")
        {
            var uuid = Generators.Uuid();
            AddAnswer(uuid, "Новый UUID · Enter — скопировать", Icons.Key, uuid);
            return;
        }

        var password = Generators.Password((int)parsed.Number);
        _results.Add(new Result(password, $"Пароль, {password.Length} знаков · Enter — скопировать мимо истории буфера", Icons.Key, () =>
        {
            _services.CopyText(password, remember: false);
            _services.Notify("Пароль скопирован — в историю буфера он не попал", Icons.Key);
        }));
    }

    private void AddAwake(TimeSpan delay)
    {
        var awake = _services.Awake;
        if (delay > TimeSpan.Zero)
            _results.Add(new Result($"Не спать {IslandActions.Human(delay)}", "Компьютер не уснёт, потом режим выключится сам", Icons.Coffee, () => _actions.StartAwake(delay)));
        else if (!awake.IsOn)
            _results.Add(new Result("Не спать", "Компьютер не уснёт, пока не выключите режим · можно со сроком: «не спать 2 часа»", Icons.Coffee, () => _actions.StartAwake(null)));

        if (awake.IsOn)
            _results.Add(new Result("Выключить режим «Не спать»", _actions.AwakeStatus() ?? "", Icons.Coffee, _actions.ToggleAwake));
    }

    private void AddPowerCommands(string text)
    {
        // Короткий запрос совпал бы с чем угодно, а выключать компьютер по двум буквам не стоит.
        if (text.Length < 3)
            return;

        bool Has(params string[] names) => names.Any(name => Matches(name, text));

        if (Has("Спящий режим", "Сон", "Усыпить компьютер", "sleep"))
            _results.Add(new Result("Спящий режим", "Усыпить компьютер", Icons.Moon, _actions.SleepComputer));
        if (Has("Выключить компьютер", "Завершение работы", "shutdown", "power off"))
            _results.Add(new Result("Выключить компьютер", $"Через {Platform.Power.SystemPower.ShutdownDelay} секунд — уведомление в острове отменяет", Icons.Power, () => _actions.ShutdownComputer(restart: false)));
        if (Has("Перезагрузить компьютер", "Перезагрузка", "restart", "reboot"))
            _results.Add(new Result("Перезагрузить компьютер", $"Через {Platform.Power.SystemPower.ShutdownDelay} секунд — уведомление в острове отменяет", Icons.Refresh, () => _actions.ShutdownComputer(restart: true)));
        if (Has("Отменить выключение", "shutdown cancel", "abort"))
            _results.Add(new Result("Отменить выключение", "Если выключение или перезагрузка уже назначены", Icons.Undo, _actions.CancelShutdown));
        if (Has("Очистить корзину", "Корзина", "recycle bin", "trash"))
            _results.Add(new Result("Очистить корзину", IslandActions.RecycleBinSummary(), Icons.Delete, _actions.EmptyRecycleBin));
    }

    private void AddMatches(string text)
    {
        foreach (var app in _services.Apps.Search(text, 6))
            _results.Add(new Result(app.Name, _actions.IsAppPinned(app.ShellId) ? "Приложение · в полоске панели" : "Приложение", Icons.App, () => AppCatalog.Launch(app), app.ParsingName, App: app));

        // Открытые окна: Enter переключает на окно, а не запускает программу заново.
        if (text.Length >= 2)
        {
            foreach (var window in OpenWindows.Search(Windows(), text, 3))
                _results.Add(new Result(window.Title.Length > 60 ? window.Title[..60] + "…" : window.Title, $"Открытое окно · {window.Process}", Icons.App, () => OpenWindows.Activate(window.Handle)));
        }

        foreach (var tool in IslandActions.Catalog.Where(tool => Matches(tool.Title, text)))
            _results.Add(new Result(tool.Title, tool.Hint, tool.Glyph, () => _actions.Run(tool.Id)));

        if (Matches("Сбросить секундомер", text) && text.Length >= 3 && _services.Stopwatch.IsActive)
            _results.Add(new Result("Сбросить секундомер", Core.Focus.LapTimer.Format(_services.Stopwatch.Elapsed(DateTime.Now)), Icons.Undo, _actions.ResetStopwatch));

        if (WebShortcuts.Find(text) is { } link)
            _results.Add(new Result(link.Title, link.Subtitle, Icons.Globe, () => IslandActions.OpenExternal(link.Url)));

        (string Title, string Page, string Glyph)[] pages =
        [
            ("Буфер обмена", "clipboard", Icons.Clipboard), ("Полка", "shelf", Icons.Shelf), ("Заметки", "notes", Icons.Note),
            ("Таймеры", "timers", Icons.Timer), ("Погода", "weather", Icons.Sun), ("Центр управления", "control", Icons.Control),
            ("Персонажи", "heroes", Icons.Emoji), ("Чат", "chat", Icons.Chat), ("Календарь", "calendar", Icons.Calendar),
            ("Виджеты", "widgets", Icons.Widgets), ("История снимков", "shots", Icons.Gallery), ("Переводчик", "translate", Icons.Translate),
            ("Телефон", "phone", Icons.Phone), ("Микшер — громкость приложений", "mixer", Icons.Mixer),
            ("Шаблоны текста", "snippets", Icons.Snippet), ("Недавние файлы и загрузки", "recent", Icons.History), ("Помодоро — фокус и перерывы", "pomodoro", Icons.Focus)
        ];
        foreach (var (title, page, glyph) in pages.Where(page => Matches(page.Title, text)))
            _results.Add(new Result(title, "Раздел острова", glyph, () => _island.OpenPinned(page)));

        if (Matches("Настройки", text))
            _results.Add(new Result("Настройки", "Параметры острова", Icons.Settings, _actions.OpenSettings));
        if (Matches("Заблокировать компьютер", text) || Matches("lock", text))
            _results.Add(new Result("Заблокировать компьютер", "Windows", Icons.Lock, () => IslandActions.OpenExternal("rundll32.exe"), Arguments: "user32.dll,LockWorkStation"));
        AddPowerCommands(text);

        // Файлы ищутся в фоне (индекс поиска Windows) и подставляются сюда, когда найдутся.
        _fileSlot = _results.Count;
        foreach (var file in _foundFor == text ? _foundFiles : [])
            _results.Add(new Result(System.IO.Path.GetFileName(file), System.IO.Path.GetDirectoryName(file) ?? "", Icons.Document, () => IslandActions.OpenExternal(file), file));
        if (_foundFor != text)
            _ = FindFilesAsync(text);

        foreach (var snippet in _services.Snippets.List(text, 3))
        {
            var preview = snippet.Body.ReplaceLineEndings(" ");
            _results.Add(new Result(snippet.Title, "Шаблон — Enter вставит: " + (preview.Length > 60 ? preview[..60] + "…" : preview), Icons.Snippet, () =>
            {
                var expanded = SnippetStore.Expand(snippet.Body, IslandServices.ClipboardText(), DateTime.Now);
                _services.PasteText(expanded, _previous);
                _services.Snippets.MarkUsed(snippet.Id);
            }));
        }

        foreach (var note in _services.Notes.List(text).Take(3))
            _results.Add(new Result(note.Title, "Заметка", Icons.Note, () => _island.OpenPinned("notes")));

        foreach (var clip in _services.Clips.Search(text, "text", 3))
        {
            var preview = (clip.Text ?? "").ReplaceLineEndings(" ");
            _results.Add(new Result(preview.Length > 70 ? preview[..70] + "…" : preview, "Из буфера — Enter скопирует", Icons.Clipboard, () =>
            {
                _services.CopyText(clip.Text ?? "");
                _services.Notify("Скопировано", Icons.Copy);
            }));
        }

        AddTextTools(text, exact: false);

        if (text.Length >= 3)
        {
            _results.Add(new Result($"Спросить ИИ: «{Short(text)}»", "Ответ появится во вкладке «Чат»", Icons.Sparkle, () => _island.AskChat(text)));
            _results.Add(new Result($"Искать в интернете: «{Short(text)}»", "Откроется браузер", Icons.Globe, () => IslandActions.OpenExternal("https://www.google.com/search?q=" + Uri.EscapeDataString(text))));
        }
    }

    private async Task FindFilesAsync(string text)
    {
        var generation = ++_fileSearch;

        // Короткая пауза: пока пользователь печатает, индекс на каждую букву не дёргаем.
        await Task.Delay(140);
        if (generation != _fileSearch)
            return;

        var files = await Task.Run(() => FileSearch.Find(text, 5));
        if (generation != _fileSearch || _input.Text.Trim() != text)
            return;

        _foundFor = text;
        _foundFiles = files;
        if (files.Count == 0)
            return;

        // Вставляем на место файлов и сохраняем выбранную строку.
        var selected = _selected;
        var slot = Math.Clamp(_fileSlot, 0, _results.Count);
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            _results.Insert(slot + i, new Result(System.IO.Path.GetFileName(file), System.IO.Path.GetDirectoryName(file) ?? "", Icons.Document, () => IslandActions.OpenExternal(file), file));
        }

        Rebuild();
        Select(selected >= slot ? selected + files.Count : selected);
    }

    private static bool Matches(string title, string query) => title.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    private static string Short(string text) => text.Length > 36 ? text[..36] + "…" : text;

    private void Rebuild()
    {
        _list.Children.Clear();
        var count = Math.Min(_results.Count, 9);
        for (var i = 0; i < count; i++)
        {
            var index = i;
            var result = _results[i];

            var icon = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(9), Background = Ui.Chip, Child = Ui.Icon(result.Glyph, 14, Ui.Muted) };
            if (result.Swatch is { } swatch && ColorConverter.ConvertFromString(swatch) is Color color)
            {
                // Образец цвета вместо значка.
                icon.Background = new SolidColorBrush(color);
                icon.BorderBrush = Ui.SurfaceStroke;
                icon.BorderThickness = new Thickness(1);
                icon.Child = null;
            }

            if (result.ParsingName is { } name)
                _ = LoadIconAsync(name, icon);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            text.Children.Add(Ui.Label(result.Title, 13.5, weight: FontWeights.Medium));
            if (result.Subtitle.Length > 0)
                text.Children.Add(Ui.Label(result.Subtitle, 11.5, Ui.Faint));

            var row = Ui.Columns("auto", "*");
            row.Children.Add(icon.At(0, 0));
            row.Children.Add(text.At(0, 1));

            var button = Ui.BareButton(row, () => Execute(index), new Thickness(10, 7, 10, 7));
            button.MouseEnter += (_, _) => Select(index);
            _list.Children.Add(button);
        }

        if (count == 0)
            _list.Children.Add(Ui.Label("Ничего не найдено", 13, Ui.Faint).Margin(12, 10, 0, 10));
        Select(0);
    }

    private void Select(int index)
    {
        var count = _list.Children.OfType<Button>().Count();
        if (count == 0)
        {
            _selected = 0;
            return;
        }

        _selected = (index % count + count) % count;
        var i = 0;
        foreach (var button in _list.Children.OfType<Button>())
            button.Background = i++ == _selected ? Ui.Chip : Brushes.Transparent;
    }

    private void Execute(int index)
    {
        if (index < 0 || index >= _results.Count)
            return;

        var result = _results[index];
        if (result.KeepOpen)
        {
            result.Run();
            return;
        }

        Remember(_input.Text.Trim());
        Hide();
        try
        {
            if (result.Arguments is { } arguments)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("rundll32.exe", arguments) { UseShellExecute = false });
            else
                result.Run();
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }

    private static async Task LoadIconAsync(string parsingName, Border host)
    {
        if (!IconCache.TryGetValue(parsingName, out var source))
        {
            var image = await Task.Run(() => ShellThumbnail.Get(parsingName, 40, iconOnly: true));
            source = image is null ? null : Ui.Bitmap(image);
            IconCache[parsingName] = source;
        }

        if (source is null)
            return;

        host.Background = Brushes.Transparent;
        host.Child = new Image { Source = source, Width = 26, Height = 26 };
    }

    /// <param name="ParsingName">Имя для оболочки, по которому берётся настоящий значок.</param>
    /// <param name="Arguments">Аргументы rundll32 для системных действий.</param>
    /// <param name="App">Приложение — его можно закрепить в полоске панели (Ctrl+P).</param>
    /// <param name="KeepOpen">Действие не закрывает строку (подставить прошлый запрос).</param>
    /// <param name="Swatch">Цвет «#RRGGBB»: вместо значка рисуется образец.</param>
    private sealed record Result(string Title, string Subtitle, string Glyph, Action Run, string? ParsingName = null, string? Arguments = null, AppEntry? App = null, bool KeepOpen = false, string? Swatch = null);

    // ── История запросов ─────────────────────────────────────────────────────

    /// <param name="direction">1 — более старый запрос, −1 — более новый.</param>
    private void StepHistory(int direction)
    {
        if (_history.Count == 0)
            return;

        _historyIndex = Math.Clamp(_historyIndex + direction, -1, _history.Count - 1);
        _input.Text = _historyIndex < 0 ? "" : _history[_historyIndex];
        _input.CaretIndex = _input.Text.Length;
    }

    private void Remember(string query)
    {
        if (query.Length == 0)
            return;

        _history.RemoveAll(item => string.Equals(item, query, StringComparison.CurrentCultureIgnoreCase));
        _history.Insert(0, query);
        if (_history.Count > HistoryLimit)
            _history.RemoveRange(HistoryLimit, _history.Count - HistoryLimit);

        try
        {
            _services.Values.Set(HistoryKey, System.Text.Json.JsonSerializer.Serialize(_history));
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }

    private List<string> LoadHistory()
    {
        try
        {
            return _services.Values.Get(HistoryKey) is { } json
                ? System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? []
                : [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    /// <summary>Стирает историю запросов (кнопка в настройках).</summary>
    public void ClearHistory()
    {
        _history.Clear();
        _historyIndex = -1;
        _services.Values.Remove(HistoryKey);
    }
}
