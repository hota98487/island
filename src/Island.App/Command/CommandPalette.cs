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
        Deactivated += (_, _) =>
        {
            if (!App.Offscreen)
                Hide();
        };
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

            default:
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
        _results.Add(new Result("Настройки", "Внешний вид, чат, запись, лицензия", Icons.Settings, _actions.OpenSettings));
    }

    private void AddMatches(string text)
    {
        foreach (var app in _services.Apps.Search(text, 6))
            _results.Add(new Result(app.Name, _actions.IsAppPinned(app.ShellId) ? "Приложение · в полоске панели" : "Приложение", Icons.App, () => AppCatalog.Launch(app), app.ParsingName, App: app));

        foreach (var tool in IslandActions.Catalog.Where(tool => Matches(tool.Title, text)))
            _results.Add(new Result(tool.Title, tool.Hint, tool.Glyph, () => _actions.Run(tool.Id)));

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
    private sealed record Result(string Title, string Subtitle, string Glyph, Action Run, string? ParsingName = null, string? Arguments = null, AppEntry? App = null, bool KeepOpen = false);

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
