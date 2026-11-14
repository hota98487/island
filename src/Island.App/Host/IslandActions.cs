using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Island.App.Capture;
using Island.App.Command;
using Island.App.Controls;
using Island.App.Overlay;
using Island.App.Settings;
using Island.Core.Commands;
using Island.Core.Licensing;
using Island.Core.Text;
using Island.Platform.Audio;
using Island.Platform.Capture;
using Island.Platform.Display;
using Island.Platform.Storage;
using Island.Platform.Voice;
using Island.Platform.Personalization;
using Island.Platform.Shell;

namespace Island.App.Host;

/// <summary>Инструмент сетки на вкладке «Главная».</summary>
/// <param name="Feature">Функция Pro, без которой инструмент закрыт после пробного срока.</param>
public sealed record ToolInfo(string Id, string Title, string Glyph, string Hint, ProFeature? Feature = null);

/// <summary>
/// Действия острова: снимки, распознавание, QR, пипетка, запись, чистый текст, командная строка.
/// Один и тот же код вызывается из сетки инструментов, командной панели, трея и командной строки.
/// </summary>
public sealed class IslandActions
{
    private readonly IslandServices _services;
    private readonly IslandWindow _window;
    private CommandPalette? _palette;
    private SettingsWindow? _settings;
    private bool _capturing;
    private bool _translating;
    private bool _brightnessBusy;
    private int _brightnessPending;
    private int? _brightness;
    private long _brightnessRead;

    public IslandActions(IslandServices services, IslandWindow window)
    {
        _services = services;
        _window = window;
        services.TextCopied += OfferAi;
    }

    /// <summary>Все инструменты, из которых пользователь собирает сетку.</summary>
    public static readonly IReadOnlyList<ToolInfo> Catalog =
    [
        new("region", "Область", Icons.Crop, "Снимок выделенной области с разметкой"),
        new("screen", "Весь экран", Icons.FullScreen, "Снимок всего экрана"),
        new("ocr", "Текст с экрана", Icons.TextScan, "Выделите область — текст попадёт в буфер", ProFeature.Ocr),
        new("qr", "QR-код", Icons.Qr, "Прочитать QR-код с экрана или создать свой", ProFeature.QrCode),
        new("picker", "Пипетка", Icons.Eyedropper, "Цвет любой точки экрана"),
        new("plain", "Чистый текст", Icons.PlainText, "Убрать оформление из скопированного текста"),
        new("record", "Запись экрана", Icons.Record, "Запись экрана со звуком", ProFeature.ScreenRecording),
        new("command", "Команда", Icons.Command, "Командная строка · Alt+Пробел"),
        new("theme", "Тёмная тема", Icons.Moon, "Переключить тему Windows"),
        new("mute", "Без звука", Icons.Mute, "Выключить или включить звук"),
        new("note", "Заметка", Icons.Note, "Открыть заметки"),
        new("timer", "Таймер 5 мин", Icons.Timer, "Быстрый таймер на пять минут"),
        new("voice", "Голос", Icons.Microphone, "Скажите заметку или «напомни через час…» · Ctrl+Alt+M"),
        new("translate", "Перевод", Icons.Translate, "Перевести выделенный текст · Ctrl+Alt+T"),
        new("focus", "Не беспокоить", Icons.Moon, "Остров молчит о фоновом и показывает только важное"),
        new("audio", "Аудиовыход", Icons.Speaker, "Переключить устройство вывода звука · Ctrl+Alt+A"),
        new("shots", "Снимки", Icons.Gallery, "История снимков и записей экрана"),
        new("calendar", "Календарь", Icons.Calendar, "Месяц и ближайшие события"),
        new("mixer", "Микшер", Icons.Mixer, "Громкость каждой программы отдельно"),
        new("snippets", "Шаблоны", Icons.Snippet, "Частые фразы, почты и адреса в один щелчок"),
        new("pomodoro", "Помодоро", Icons.Focus, "Фокус 25 минут, потом перерыв"),
        new("recent", "Недавние", Icons.History, "Последние документы, картинки и загрузки")
    ];

    public ToolInfo? Find(string id) => Catalog.FirstOrDefault(tool => tool.Id == id);

    public void Run(string id)
    {
        var tool = Find(id);
        if (tool?.Feature is { } feature && !_services.License.Allows(feature))
        {
            _services.Notify(new ToastInfo($"«{tool.Title}» — функция Pro. Нажмите, чтобы ввести ключ", Icons.Lock, "warn", 4, () => OpenSettings("license")));
            return;
        }

        switch (id)
        {
            case "region":
                _ = CaptureRegionAsync(CaptureMode.Shot);
                break;
            case "screen":
                _ = CaptureScreenAsync();
                break;
            case "ocr":
                _ = CaptureRegionAsync(CaptureMode.Text);
                break;
            case "qr":
                _ = ScanQrAsync();
                break;
            case "picker":
                _ = CaptureRegionAsync(CaptureMode.Color);
                break;
            case "plain":
                PlainTextClipboard();
                break;
            case "record":
                _ = ToggleRecordAsync();
                break;
            case "command":
                OpenCommandPalette();
                break;
            case "theme":
                ThemeSwitch.SetDark(!ThemeSwitch.IsDark());
                _services.Notify(ThemeSwitch.IsDark() ? "Тёмная тема включена" : "Светлая тема включена", Icons.Moon, "info");
                break;
            case "mute":
                var mute = !_services.Volume.GetMute();
                _services.Volume.SetMute(mute);
                _services.Notify(mute ? "Звук выключен" : "Звук включён", mute ? Icons.Mute : Icons.Volume, "info");
                break;
            case "note":
                _window.OpenPinned("notes");
                break;
            case "timer":
                _services.Reminders.Add(TimeSpan.FromMinutes(5), "Таймер");
                _services.Notify("Таймер на 5 минут запущен", Icons.Timer, "info");
                break;
            case "voice":
                _ = VoiceNoteAsync();
                break;
            case "translate":
                _ = TranslateSelectionAsync();
                break;
            case "focus":
                ToggleFocus();
                break;
            case "audio":
                NextAudioDevice();
                break;
            case "shots":
                _window.OpenPinned("shots");
                break;
            case "calendar":
                _window.OpenPinned("calendar");
                break;
            case "mixer":
            case "snippets":
            case "pomodoro":
            case "recent":
                _window.OpenPinned(id);
                break;
        }
    }

    // ── Громкость, яркость, аудиоустройство ──────────────────────────────────

    /// <param name="step">На сколько изменить громкость, в долях: 0.02 — два процента.</param>
    public void AdjustVolume(double step)
    {
        var volume = _services.Volume;
        if (!volume.Available)
            return;

        var level = Math.Clamp(Math.Round((volume.GetScalar() + step) * 50) / 50, 0, 1);
        volume.SetScalar((float)level);
        if (step > 0 && volume.GetMute())
            volume.SetMute(false);

        var muted = level <= 0.001 || volume.GetMute();
        _services.Notify(new ToastInfo($"Громкость {level:0%}", muted ? Icons.Mute : Icons.Volume, "info", 1.5, Tag: "level", Level: level));
    }

    /// <param name="step">На сколько процентов изменить яркость.</param>
    public async void AdjustBrightness(int step)
    {
        if (_brightnessBusy)
        {
            // Монитор отвечает медленно: пока идёт запрос, нажатия копятся и уйдут одним шагом.
            _brightnessPending += step;
            return;
        }

        _brightnessBusy = true;
        try
        {
            while (step != 0)
            {
                var delta = step;
                var result = await Task.Run(() =>
                {
                    // Чтение яркости небыстрое, поэтому пять секунд верим прошлому значению.
                    if (_brightness is null || Environment.TickCount64 - _brightnessRead > 5000)
                        _brightness = Brightness.Get();
                    if (_brightness is not { } current)
                        return (int?)null;

                    var next = Math.Clamp(current + delta, 0, 100);
                    if (!Brightness.Set(next))
                        return null;

                    _brightness = next;
                    _brightnessRead = Environment.TickCount64;
                    return next;
                });

                if (result is not { } value)
                {
                    _brightnessPending = 0;
                    _services.Notify(new ToastInfo("Яркостью этого экрана управлять нельзя", Icons.Brightness, "warn", 2.4, Tag: "level"));
                    return;
                }

                _services.Notify(new ToastInfo($"Яркость {value}%", Icons.Brightness, "info", 1.5, Tag: "level", Level: value / 100.0));
                step = _brightnessPending;
                _brightnessPending = 0;
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
        finally
        {
            _brightnessBusy = false;
        }
    }

    public async void NextAudioDevice()
    {
        try
        {
            var next = await Task.Run(AudioDevices.SwitchToNext);
            _services.Volume.Invalidate();
            _services.Notify(next is null
                ? new ToastInfo("Другого устройства вывода нет", Icons.Speaker, "warn", 2.4, Tag: "audio")
                : new ToastInfo(next.Name, Icons.Speaker, "info", 2.2, Tag: "audio"));
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }

    public void SetAudioDevice(AudioDevice device)
    {
        if (!AudioDevices.SetDefault(device.Id))
        {
            _services.Notify("Windows не дала сменить устройство вывода", Icons.Warning, "warn");
            return;
        }

        _services.Volume.Invalidate();
        _services.Notify(new ToastInfo(device.Name, Icons.Speaker, "info", 2.2, Tag: "audio"));
    }

    // ── Программы в полоске ──────────────────────────────────────────────────

    public bool IsAppPinned(string shellId) => _services.Settings.Current.PinnedApps.Any(app => string.Equals(app.ShellId, shellId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Закрепляет программу в нижней полоске панели или убирает её оттуда. Возвращает новое состояние.</summary>
    public bool TogglePinnedApp(AppEntry entry)
    {
        var settings = _services.Settings.Current;
        var existing = settings.PinnedApps.FirstOrDefault(app => string.Equals(app.ShellId, entry.ShellId, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            settings.PinnedApps.Remove(existing);
            _services.Settings.Save();
            _services.Notify(new ToastInfo($"{entry.Name} убрана из полоски", Icons.Close, "info", 2.4, Tag: "pin-app"));
            return false;
        }

        if (settings.PinnedApps.Count >= Core.Settings.IslandSettings.MaxPinnedApps)
        {
            _services.Notify(new ToastInfo($"В полоске уже {Core.Settings.IslandSettings.MaxPinnedApps} программ — уберите одну", Icons.Warning, "warn", 3, Tag: "pin-app"));
            return false;
        }

        settings.PinnedApps.Add(new Core.Settings.PinnedApp { Name = entry.Name, ShellId = entry.ShellId, InAppsFolder = entry.InAppsFolder });
        _services.Settings.Save();
        _services.Notify(new ToastInfo($"{entry.Name} — в нижней полоске панели", Icons.Pin, "ok", 2.4, Tag: "pin-app"));
        return true;
    }

    // ── Помодоро и горячие клавиши ───────────────────────────────────────────

    /// <summary>Старт, пауза или продолжение помодоро — из горячей клавиши и трея.</summary>
    public void TogglePomodoro()
    {
        var timer = _services.Pomodoro;
        var now = DateTime.Now;
        timer.Toggle(now);
        var text = timer.IsPaused
            ? $"Помодоро на паузе · {Core.Focus.Pomodoro.Format(timer.Remaining(now))}"
            : $"{Core.Focus.Pomodoro.Describe(timer.Phase)} · {Core.Focus.Pomodoro.Format(timer.Remaining(now))}";
        _services.Notify(new ToastInfo(text, Icons.Focus, "info", 2.4, () => _window.OpenPinned("pomodoro"), Tag: "pomodoro"));
    }

    /// <summary>Снимает глобальные сочетания, пока в настройках записывают новое.</summary>
    public void SuspendHotkeys(bool suspended) => _window.SetHotkeysSuspended(suspended);

    // ── «Не беспокоить» ──────────────────────────────────────────────────────

    public void ToggleFocus()
    {
        var settings = _services.Settings.Current;
        settings.FocusMode = !settings.FocusMode;
        _services.Settings.Save();
        _services.Notify(new ToastInfo(
            settings.FocusMode ? "Не беспокоить: остров показывает только важное" : "Режим «Не беспокоить» выключен",
            Icons.Moon,
            "info",
            2.6,
            Tag: "focus"));
    }

    // ── Перевод ──────────────────────────────────────────────────────────────

    /// <summary>Горячая клавиша: копирует выделенное в активном окне и показывает перевод в острове.</summary>
    public async Task TranslateSelectionAsync()
    {
        if (_translating)
            return;

        _translating = true;
        try
        {
            string? before = null;
            try
            {
                before = Clipboard.ContainsText() ? Clipboard.GetText() : null;
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
            }

            // Копирование ради перевода не должно попасть в историю буфера и вызвать подсказку ИИ.
            _services.MuteClipboardBriefly();
            var sequence = TextPaster.ClipboardSequence;
            await TextPaster.SendCopyAsync();
            for (var i = 0; i < 20 && TextPaster.ClipboardSequence == sequence; i++)
                await Task.Delay(25);

            // Буфер не изменился — значит, ничего не было выделено. Открываем переводчик,
            // чтобы текст можно было ввести руками.
            if (TextPaster.ClipboardSequence == sequence)
            {
                _window.OpenPinned("translate");
                return;
            }

            await Task.Delay(40);
            string selected;
            try
            {
                selected = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : "";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                selected = "";
            }

            // Возвращаем в буфер то, что лежало там до перевода.
            if (before is not null && before != selected)
                _services.CopyText(before, remember: false);

            if (selected.Length == 0)
                _window.OpenPinned("translate");
            else
                TranslateText(selected);
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
        finally
        {
            _translating = false;
        }
    }

    /// <summary>Открывает страницу перевода с этим текстом.</summary>
    public void TranslateText(string text)
    {
        _window.OpenPinned("translate");
        _window.Panel.Translate(text);
    }

    // ── ИИ для скопированного текста ─────────────────────────────────────────

    public static readonly (string Id, string Title, string Glyph)[] AiActions =
    [
        ("translate", "Перевести", Icons.Translate),
        ("fix", "Исправить ошибки", Icons.Edit),
        ("short", "Сократить", Icons.PlainText),
        ("explain", "Объяснить", Icons.Bulb)
    ];

    /// <summary>Перевод идёт во встроенный переводчик, остальное — вопросом в чат (Gemini или DeepSeek).</summary>
    public void RunAi(string action, string text)
    {
        text = text.Trim();
        if (text.Length == 0)
            return;

        if (action == "translate")
        {
            TranslateText(text);
            return;
        }

        if (!_services.License.Allows(ProFeature.AiChat))
        {
            _services.Notify(new ToastInfo("Действия ИИ — функция Pro. Нажмите, чтобы ввести ключ", Icons.Lock, "warn", 4, () => OpenSettings("license")));
            return;
        }

        if (text.Length > 6000)
            text = text[..6000];
        var prompt = action switch
        {
            "fix" => "Исправь орфографию, пунктуацию и опечатки в тексте ниже. Стиль и смысл не меняй. Верни только исправленный текст.\n\n",
            "short" => "Сократи текст ниже до главного, сохранив смысл. Верни только сокращённый текст.\n\n",
            _ => "Объясни простыми словами, о чём текст ниже.\n\n"
        };
        _window.AskChat(prompt + text);
    }

    private void OfferAi(string text)
    {
        var settings = _services.Settings.Current;
        var clean = text.Trim();
        if (!settings.ClipboardAiHint || clean.Length < 20 || clean.Length > 20_000)
            return;

        // Ссылка или путь к файлу — не тот текст, который переводят и сокращают.
        if (!clean.Contains(' ') || Uri.TryCreate(clean, UriKind.Absolute, out _))
            return;

        _services.Notify(new ToastInfo(
            "Текст скопирован — нажмите: перевести, исправить, сократить",
            Icons.Sparkle,
            "info",
            3.2,
            () => _window.OpenPinned("clipboard"),
            Tag: "clip-ai",
            Ambient: true));
    }

    // ── Голосовая заметка ────────────────────────────────────────────────────

    public async Task VoiceNoteAsync()
    {
        if (VoiceInput.IsListening)
            return;

        _services.Notify(new ToastInfo("Слушаю… скажите заметку или напоминание", Icons.Microphone, "info", 8, Tag: "voice"));
        var result = await VoiceInput.ListenAsync();
        if (result.Error is { } error)
        {
            _services.Notify(new ToastInfo(error, Icons.Microphone, "warn", 5, Tag: "voice"));
            return;
        }

        var text = result.Text.Trim().TrimEnd('.', '!', '?');
        if (text.Length == 0)
        {
            _services.Notify(new ToastInfo("Ничего не расслышал", Icons.Microphone, "warn", 2.6, Tag: "voice"));
            return;
        }

        var parsed = CommandParser.Parse(text);
        switch (parsed.Kind)
        {
            case ParsedKind.Timer:
                _services.Reminders.Add(parsed.Delay, parsed.Text);
                _services.Notify(new ToastInfo($"Таймер на {ReminderStore.Format(parsed.Delay)}: {parsed.Text}", Icons.Timer, "ok", 4, Tag: "voice"));
                return;

            case ParsedKind.Reminder:
                _services.Reminders.AddAt(parsed.Due, parsed.Text);
                _services.Notify(new ToastInfo($"Напомню {parsed.Due:d MMMM в HH:mm}: {parsed.Text}", Icons.Bell, "ok", 4, Tag: "voice"));
                return;
        }

        // «Напомни купить молоко» без времени — напоминание через час.
        foreach (var prefix in new[] { "напомни мне ", "напомни ", "напомнить " })
        {
            if (!text.StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase) || text.Length <= prefix.Length)
                continue;

            var what = char.ToUpper(text[prefix.Length]) + text[(prefix.Length + 1)..];
            _services.Reminders.Add(TimeSpan.FromHours(1), what);
            _services.Notify(new ToastInfo($"Напомню через час: {what}", Icons.Bell, "ok", 4, Tag: "voice"));
            return;
        }

        var title = char.ToUpper(text[0]) + text[1..];
        _services.Notes.Save(null, title.Length > 40 ? title[..40] : title, title);
        _services.Notify(new ToastInfo($"Заметка: {title}", Icons.Note, "ok", 4, () => _window.OpenPinned("notes"), Tag: "voice"));
    }

    public void OpenSettings() => OpenSettings(null);

    public void OpenSettings(string? section)
    {
        if (_settings is { IsLoaded: true })
        {
            if (!App.Offscreen)
                _settings.Activate();
            if (section is not null)
                _settings.ShowSection(section);
            return;
        }

        _settings = new SettingsWindow(_services, this);
        _settings.Closed += (_, _) => _settings = null;
        if (section is not null)
            _settings.ShowSection(section);
        _settings.Show();
        if (!App.Offscreen)
            _settings.Activate();
    }

    /// <summary>Открытые окна — для снимков интерфейса в проверочном режиме.</summary>
    internal Window? SettingsView => _settings;

    internal Window? PaletteView => _palette;

    internal Window? EditorView { get; private set; }

    /// <summary>Открывает редактор с нарисованной картинкой-образцом (проверочный режим).</summary>
    internal void OpenEditorSample()
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0xF2, 0xF4, 0xF8), Color.FromRgb(0xD9, 0xE2, 0xF1), 90), null, new Rect(0, 0, 900, 500));
            context.DrawRoundedRectangle(Brushes.White, null, new Rect(60, 60, 780, 380), 16, 16);
            for (var i = 0; i < 6; i++)
                context.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0xE3, 0xE7, 0xEE)), null, new Rect(100, 110 + i * 52, 700 - i * 70, 22), 8, 8);
        }

        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(900, 500, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        var editor = new EditorWindow(_services, bitmap, Path.Combine(Path.GetTempPath(), "island-sample.png"));
        EditorView = editor;
        editor.Show();
    }

    public void ClearCommandHistory()
    {
        if (_palette is not null)
            _palette.ClearHistory();
        else
            _services.Values.Remove("palette.history");
        _services.Notify("История командной строки очищена", Icons.Delete, "info");
    }

    public void OpenCommandPalette(string? text = null)
    {
        _palette ??= new CommandPalette(_services, _window, this);
        _palette.Open(text);
    }

    // ── Снимки ───────────────────────────────────────────────────────────────

    private async Task CaptureRegionAsync(CaptureMode mode)
    {
        if (_capturing)
            return;

        _capturing = true;
        CaptureResult? result;
        try
        {
            using (_window.Suspend())
            {
                // Острову нужно время исчезнуть с экрана, иначе он попадёт в кадр.
                await Task.Delay(90);
                result = await CaptureSession.RunAsync(mode);
            }
        }
        finally
        {
            _capturing = false;
        }

        if (result is null)
            return;

        try
        {
            switch (mode)
            {
                case CaptureMode.Shot when result.Image is { } image:
                    FinishShot(image);
                    break;
                case CaptureMode.Text when result.Image is { } image:
                    await FinishTextAsync(image);
                    break;
                case CaptureMode.Qr when result.Image is { } image:
                    FinishQr(QrTools.Decode(image));
                    break;
                case CaptureMode.Color when result.Color is { } color:
                    var hex = Ui.Hex(color);
                    _services.CopyText(hex);
                    _services.Notify(new ToastInfo($"{hex} · rgb({color.R}, {color.G}, {color.B})", Icons.Eyedropper, "ok", 3, Swatch: color));
                    break;
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
            _services.Notify(ex.Message, Icons.Warning, "error");
        }
    }

    private async Task CaptureScreenAsync()
    {
        if (_capturing)
            return;

        _capturing = true;
        CapturedImage image;
        try
        {
            using (_window.Suspend())
            {
                await Task.Delay(90);
                var monitor = ScreenCapture.MonitorAtCursor();
                image = await Task.Run(() => ScreenCapture.Capture(monitor));
            }
        }
        finally
        {
            _capturing = false;
        }

        FinishShot(image);
    }

    /// <summary>Снимок сохраняется в папку, копируется в буфер и, если включено, открывается в редакторе.</summary>
    private void FinishShot(CapturedImage image)
    {
        var bitmap = Ui.Bitmap(image);
        var path = ScreenCapture.NewFileName(_services.CaptureFolder, "Снимок", "png");
        File.WriteAllBytes(path, Ui.EncodePng(bitmap));
        _services.CopyImage(bitmap);

        if (_services.Settings.Current.CaptureOpenEditor)
        {
            new EditorWindow(_services, bitmap, path).Show();
            _services.Notify("Снимок в буфере", Icons.Crop);
        }
        else
        {
            _services.Notify(new ToastInfo("Снимок в буфере — нажмите, чтобы разметить", Icons.Crop, "ok", 4, () => new EditorWindow(_services, bitmap, path).Show()));
        }
    }

    private async Task FinishTextAsync(CapturedImage image)
    {
        var text = await OcrReader.ReadAsync(image);
        if (text.Length == 0)
        {
            _services.Notify("Текст не найден", Icons.TextScan, "warn");
            return;
        }

        _services.CopyText(text);
        _services.Notify($"Текст скопирован · {text.Length} симв.", Icons.TextScan);
    }

    private async Task ScanQrAsync()
    {
        if (_capturing)
            return;

        _capturing = true;
        var found = new List<string>();
        try
        {
            using (_window.Suspend())
            {
                await Task.Delay(90);
                var monitors = ScreenCapture.Monitors();
                found = await Task.Run(() => monitors.SelectMany(monitor => QrTools.Decode(ScreenCapture.Capture(monitor))).Distinct().ToList());
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
        finally
        {
            _capturing = false;
        }

        FinishQr(found);
    }

    private void FinishQr(IReadOnlyList<string> codes)
    {
        _window.OpenPinned("qr");
        if (_window.Panel.CurrentPage == "qr")
            Pages.QrPage.Latest?.ShowResults(codes);

        if (codes.Count == 0)
        {
            _services.Notify("QR-код на экране не найден", Icons.Qr, "warn");
            return;
        }

        _services.CopyText(codes[0]);
        _services.Notify(codes.Count == 1 ? "QR-код прочитан и скопирован" : $"Найдено кодов: {codes.Count}", Icons.Qr);
    }

    /// <summary>Запускает выделение области для поиска QR-кода (кнопка на странице QR).</summary>
    public void ScanQrRegion() => _ = CaptureRegionAsync(CaptureMode.Qr);

    // ── Чистый текст ─────────────────────────────────────────────────────────

    private void PlainTextClipboard()
    {
        string text;
        try
        {
            text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            text = "";
        }

        if (text.Length == 0)
        {
            _services.Notify("В буфере нет текста", Icons.PlainText, "warn");
            return;
        }

        var clean = PlainText.Clean(text);
        _services.CopyText(clean, remember: false);
        _services.Notify("Чистый текст в буфере", Icons.PlainText);
    }

    // ── Запись экрана ────────────────────────────────────────────────────────

    private async Task ToggleRecordAsync()
    {
        var recorder = _services.Recorder;
        if (recorder.IsRecording)
        {
            var path = await recorder.StopAsync();
            WindowChrome.SetExcludedFromCapture(_window.Hwnd, false);
            if (path is null)
            {
                _services.Notify("Запись не сохранилась: " + (recorder.LastError ?? "неизвестная ошибка"), Icons.Warning, "error");
                return;
            }

            _services.Notify(new ToastInfo("Запись сохранена — нажмите, чтобы открыть папку", Icons.Video, "ok", 5, () => Reveal(path)));
            return;
        }

        var options = _services.Settings.Current;
        var monitor = ScreenCapture.MonitorAtCursor();
        var output = ScreenCapture.NewFileName(_services.CaptureFolder, "Запись", "mp4");
        if (options.RecordHideIsland)
            WindowChrome.SetExcludedFromCapture(_window.Hwnd, true);

        var started = await recorder.StartAsync(new RecordOptions(monitor.Left, monitor.Top, monitor.Width, monitor.Height, options.RecordFps, options.RecordSystemAudio, options.RecordMicrophone, output));
        if (!started)
        {
            WindowChrome.SetExcludedFromCapture(_window.Hwnd, false);
            _services.Notify("Не удалось начать запись: " + (recorder.LastError ?? "неизвестная ошибка"), Icons.Warning, "error");
            return;
        }

        _services.Notify("Запись идёт. Остановить — той же кнопкой", Icons.Record, "info");
    }

    public static void Reveal(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }

    public static void OpenExternal(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }
}
