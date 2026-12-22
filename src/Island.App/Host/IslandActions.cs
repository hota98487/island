using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using Island.App.Capture;
using Island.App.Command;
using Island.App.Controls;
using Island.App.Overlay;
using Island.App.Settings;
using Island.Core.Commands;
using Island.Core.Focus;
using Island.Core.Localization;
using Island.Core.Text;
using Island.Platform.Audio;
using Island.Platform.Capture;
using Island.Platform.Display;
using Island.Platform.Personalization;
using Island.Platform.Power;
using Island.Platform.Shell;
using Island.Platform.Storage;
using Island.Platform.Update;
using Island.Platform.Voice;

namespace Island.App.Host;

/// <summary>Инструмент сетки на вкладке «Главная».</summary>
public sealed record ToolInfo(string Id, string Title, string Glyph, string Hint);

/// <summary>
/// Действия острова: снимки, распознавание, QR, пипетка, запись, чистый текст, командная строка.
/// Один и тот же код вызывается из сетки инструментов, командной панели, трея и командной строки.
/// </summary>
public sealed partial class IslandActions
{
    private readonly IslandServices _services;
    private readonly IslandWindow _window;
    private CommandPalette? _palette;
    private SettingsWindow? _settings;
    private bool _capturing;
    private Task<bool>? _recordTransition;
    private bool _selectionBusy;
    private bool _brightnessBusy;
    private int _brightnessPending;
    private int? _brightness;
    private long _brightnessRead;

    public IslandActions(IslandServices services, IslandWindow window)
    {
        _services = services;
        _window = window;
        services.TextCopied += OfferAi;
        services.MemoryTrimming += () =>
        {
            ShellThumbnail.ClearCache();
            CommandPalette.ReleaseIcons();
            Pages.MixerPage.ReleaseIcons();
            Pages.RecentPage.ReleaseThumbs();
        };
    }

    /// <summary>Запрос закрепить снимок экрана поверх всех окон.</summary>
    public event Action<CapturedImage>? PinCaptureRequested;

    /// <summary>Запрос отправить снимок экрана напрямую в ИИ-чат.</summary>
    public event Action<CapturedImage>? SendCaptureToAiRequested;

    /// <summary>Все инструменты, из которых пользователь собирает сетку.</summary>
    public static readonly IReadOnlyList<ToolInfo> Catalog =
    [
        new("region", "Область", Icons.Crop, "Снимок выделенной области с разметкой"),
        new("screen", "Весь экран", Icons.FullScreen, "Снимок всего экрана"),
        new("ocr", "Текст с экрана", Icons.TextScan, "Выделите область — текст попадёт в буфер"),
        new("qr", "QR-код", Icons.Qr, "Прочитать QR-код с экрана или создать свой"),
        new("picker", "Пипетка", Icons.Eyedropper, "Цвет любой точки экрана"),
        new("plain", "Чистый текст", Icons.PlainText, "Убрать оформление из скопированного текста"),
        new("record", "Запись экрана", Icons.Record, "Запись экрана со звуком"),
        new("command", "Команда", Icons.Command, "Командная строка"),
        new("theme", "Тёмная тема", Icons.Moon, "Переключить тему Windows"),
        new("mute", "Без звука", Icons.Mute, "Выключить или включить звук"),
        new("note", "Заметка", Icons.Note, "Открыть заметки"),
        new("timer", "Таймер 5 мин", Icons.Timer, "Быстрый таймер на пять минут"),
        new("voice", "Голос", Icons.Microphone, "Скажите заметку или «напомни через час…»"),
        new("translate", "Перевод", Icons.Translate, "Перевести выделенный текст"),
        new("focus", "Не беспокоить", Icons.Moon, "Остров молчит о фоновом и показывает только важное"),
        new("audio", "Аудиовыход", Icons.Speaker, "Переключить устройство вывода звука"),
        new("shots", "Снимки", Icons.Gallery, "История снимков и записей экрана"),
        new("calendar", "Календарь", Icons.Calendar, "Месяц и ближайшие события"),
        new("mixer", "Микшер", Icons.Mixer, "Громкость каждой программы отдельно"),
        new("snippets", "Шаблоны", Icons.Snippet, "Частые фразы, почты и адреса в один щелчок"),
        new("pomodoro", "Помодоро", Icons.Focus, "Фокус 25 минут, потом перерыв"),
        new("recent", "Недавние", Icons.History, "Последние документы, картинки и загрузки"),
        new("awake", "Не спать", Icons.Coffee, "Компьютер не уснёт и не погасит экран, пока режим включён"),
        new("layout", "Раскладка", Icons.Keyboard, "Исправить выделенный текст, набранный не в той раскладке: ghbdtn → привет"),
        new("stopwatch", "Секундомер", Icons.Clock, "Старт и пауза секундомера — отсчёт виден в пилюле"),
        new("mic", "Микрофон", Icons.Microphone, "Выключить или включить микрофон для всех программ")
    ];

    private static readonly FrozenDictionary<string, ToolInfo> CatalogById =
        Catalog.ToFrozenDictionary(tool => tool.Id, StringComparer.Ordinal);

    /// <summary>Вычисляет подсказку инструмента с актуальным назначенным сочетанием клавиш из настроек.</summary>
    public string HotkeyHint(string id)
    {
        var baseHint = CatalogById.TryGetValue(id, out var tool) ? tool.Hint : "";
        var hotkeyId = MapToolToHotkeyId(id);
        if (hotkeyId is not null
            && _services.Settings.Current.Hotkeys.TryGetValue(hotkeyId, out var combo)
            && !string.IsNullOrWhiteSpace(combo))
        {
            var formatted = Hotkeys.Format(combo);
            if (formatted.Length > 0)
                return baseHint.Length > 0 ? $"{baseHint} · {formatted}" : formatted;
        }

        return baseHint;
    }

    public ToolInfo? Find(string id)
    {
        if (string.IsNullOrEmpty(id) || !CatalogById.TryGetValue(id, out var tool))
            return null;

        var hint = HotkeyHint(id);
        return hint == tool.Hint ? tool : tool with { Hint = hint };
    }

    private static string? MapToolToHotkeyId(string toolId) => toolId switch
    {
        "note" => "page:notes",
        "shots" => "page:shots",
        "calendar" => "page:calendar",
        "mixer" => "page:mixer",
        "snippets" => "page:snippets",
        "pomodoro" => "pomodoro-toggle",
        "recent" => "page:recent",
        _ => Hotkeys.Find(toolId)?.Id
    };

    public void Run(string id)
    {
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
                if (!((App)Application.Current).Exiting && _recordTransition is not { IsCompleted: false })
                    _recordTransition = ToggleRecordAsync();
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
            case "awake":
                ToggleAwake();
                break;
            case "layout":
                _ = FixLayoutAsync();
                break;
            case "stopwatch":
                ToggleStopwatch();
                break;
            case "mic":
                ToggleMicrophone();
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
        try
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
            finally
            {
                _brightnessBusy = false;
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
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

    // ── Профили фокуса, раскладка, секундомер, микрофон ──────────────────────

    /// <summary>Переключает активный профиль фокуса (Обычный, Работа, Созвон, Игры, Презентация).</summary>
    public void ApplyProfile(string profileId)
    {
        var profile = FocusProfiles.Get(profileId);
        _services.ApplyProfile(profile.Id);
        _services.Notify(new ToastInfo($"Профиль: {profile.Name}", Icons.Focus, "info", 2.6, Tag: "profile"));
    }

    private readonly record struct SelectionCapture(bool Changed, string Selected, string? Previous, uint Sequence);

    /// <summary>
    /// Общий безопасный захват выделенного текста через буфер обмена: запоминает прежний текст,
    /// отслеживает порядковый номер буфера и не засоряет историю буфера обмена.
    /// </summary>
    private async Task<SelectionCapture> ReadSelectionAsync(int preDelayMs = 0)
    {
        if (preDelayMs > 0)
            await Task.Delay(preDelayMs);

        var previous = IslandServices.ClipboardText();
        _services.MuteClipboardBriefly(2000);
        var beforeSeq = TextPaster.ClipboardSequence;
        await TextPaster.SendCopyAsync();

        for (var i = 0; i < 26 && TextPaster.ClipboardSequence == beforeSeq; i++)
            await Task.Delay(15);

        var afterSeq = TextPaster.ClipboardSequence;
        if (afterSeq == beforeSeq)
            return new SelectionCapture(Changed: false, Selected: "", Previous: previous, Sequence: afterSeq);

        string? selected = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            selected = IslandServices.ClipboardText();
            if (selected is not null)
                break;
            await Task.Delay(15);
        }

        return new SelectionCapture(Changed: true, Selected: selected ?? "", Previous: previous, Sequence: TextPaster.ClipboardSequence);
    }

    private void RestoreClipboardIfUnchanged(string? previous, string? replaced, uint expectedSequence)
    {
        if (previous is not null && previous != replaced && TextPaster.ClipboardSequence == expectedSequence)
            _services.CopyText(previous, remember: false);
    }

    /// <summary>
    /// Исправляет текст, набранный не в той раскладке: копирует выделенное в активном окне,
    /// меняет раскладку и вставляет обратно. Если ничего не выделено — правит текст в буфере.
    /// </summary>
    public async Task FixLayoutAsync()
    {
        if (_selectionBusy)
            return;

        _selectionBusy = true;
        try
        {
            // Из командной строки: ей нужно время закрыться и вернуть фокус окну с текстом.
            var capture = await ReadSelectionAsync(preDelayMs: 120);
            if (!capture.Changed)
            {
                if (string.IsNullOrWhiteSpace(capture.Previous))
                {
                    _services.Notify(new ToastInfo("Выделите текст, набранный не в той раскладке", Icons.Keyboard, "warn", 3, Tag: "layout"));
                    return;
                }

                var corrected = LayoutSwitch.Swap(capture.Previous);
                _services.CopyText(corrected, remember: false);
                _services.Notify(new ToastInfo("В буфере: " + Brief(corrected), Icons.Keyboard, "ok", 3, Tag: "layout"));
                return;
            }

            if (capture.Selected.Trim().Length == 0)
            {
                RestoreClipboardIfUnchanged(capture.Previous, capture.Selected, capture.Sequence);
                return;
            }

            var swapped = LayoutSwitch.Swap(capture.Selected);
            if (!_services.CopyText(swapped, remember: false))
                return;

            var pastedSeq = TextPaster.ClipboardSequence;
            await Task.Delay(50);
            TextPaster.SendPaste();
            await Task.Delay(140);
            RestoreClipboardIfUnchanged(capture.Previous, capture.Selected, pastedSeq);
            _services.Notify(new ToastInfo(Brief(swapped), Icons.Keyboard, "ok", 2, Tag: "layout"));
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
        finally
        {
            _selectionBusy = false;
        }
    }

    private static string Brief(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length > 48 ? line[..48] + "…" : line;
    }

    /// <summary>Старт или пауза секундомера.</summary>
    public void ToggleStopwatch()
    {
        var watch = _services.Stopwatch;
        var now = DateTime.Now;
        watch.Toggle(now);
        var text = watch.IsRunning ? "Секундомер идёт" : $"Секундомер на паузе · {Core.Focus.LapTimer.Format(watch.Elapsed(now))}";
        _services.Notify(new ToastInfo(text, Icons.Clock, "info", 1.8, () => _window.OpenPinned("timers"), Tag: "stopwatch"));
    }

    public void ResetStopwatch()
    {
        var watch = _services.Stopwatch;
        if (!watch.IsActive)
            return;

        var total = Core.Focus.LapTimer.Format(watch.Elapsed(DateTime.Now));
        watch.Reset();
        _services.Notify(new ToastInfo($"Секундомер сброшен · было {total}", Icons.Clock, "info", 2.4, Tag: "stopwatch"));
    }

    /// <summary>Выключает или включает микрофон по умолчанию — сразу для всех программ.</summary>
    public void ToggleMicrophone()
    {
        var microphone = _services.Microphone;
        if (!microphone.Available)
        {
            _services.Notify(new ToastInfo("Микрофон не найден", Icons.MicOff, "warn", 2.6, Tag: "mic"));
            return;
        }

        var mute = !microphone.GetMute();
        microphone.SetMute(mute);
        _services.Notify(new ToastInfo(mute ? "Микрофон выключен" : "Микрофон включён", mute ? Icons.MicOff : Icons.Microphone, mute ? "warn" : "ok", 2.2, Tag: "mic"));
    }

    // ── «Не спать» ───────────────────────────────────────────────────────────

    /// <summary>Включает режим «Не спать» без срока или выключает его — кнопка, трей, горячая клавиша.</summary>
    public void ToggleAwake()
    {
        if (_services.Awake.IsOn)
        {
            _services.Awake.Stop();
            _services.Notify(new ToastInfo("Режим «Не спать» выключен", Icons.Coffee, "info", 2.4, Tag: "awake"));
            return;
        }

        StartAwake(null);
    }

    /// <param name="duration">На сколько включить. null — пока не выключат.</param>
    public void StartAwake(TimeSpan? duration)
    {
        var display = _services.Settings.Current.AwakeKeepDisplay;
        if (!_services.Awake.Start(duration, display, DateTime.Now))
        {
            _services.Notify(new ToastInfo("Windows не дала включить режим «Не спать»", Icons.Warning, "warn", 3, Tag: "awake"));
            return;
        }

        var what = display ? "компьютер и экран не уснут" : "компьютер не уснёт";
        var text = duration is { } span && span > TimeSpan.Zero
            ? $"Не спать {Human(span)}: {what}"
            : $"Не спать: {what}, пока не выключите";
        _services.Notify(new ToastInfo(text, Icons.Coffee, "ok", 3.2, ToggleAwake, Tag: "awake"));
    }

    /// <summary>Срок словами: «2 ч», «1 ч 30 мин», «45 мин», «30 с».</summary>
    public static string Human(TimeSpan span)
    {
        if (span.TotalMinutes < 1)
            return $"{Math.Max(1, (int)Math.Round(span.TotalSeconds))} с";

        var minutes = (int)Math.Round(span.TotalMinutes);
        var days = minutes / 1440;
        var hours = minutes % 1440 / 60;
        var rest = minutes % 60;
        var parts = new List<string>();
        if (days > 0)
            parts.Add($"{days} дн");
        if (hours > 0)
            parts.Add($"{hours} ч");
        if (rest > 0)
            parts.Add($"{rest} мин");
        return string.Join(" ", parts);
    }

    /// <summary>Подпись состояния для шапки панели и трея: «Не спит до 18:30».</summary>
    public string? AwakeStatus()
    {
        var awake = _services.Awake;
        if (!awake.IsOn)
            return null;

        return awake.Until is { } until ? $"Не спит до {until:HH:mm}" : "Не спит";
    }

    // ── Сон, выключение, корзина ─────────────────────────────────────────────

    public void SleepComputer()
    {
        // Вызов возвращается только после пробуждения, поэтому идёт не с потока интерфейса.
        Task.Run(() =>
        {
            if (!SystemPower.Sleep())
                Application.Current?.Dispatcher.BeginInvoke(() => _services.Notify("Windows не дала уйти в сон", Icons.Warning, "warn"));
        });
    }

    /// <summary>Выключение или перезагрузка через полминуты. Щелчок по уведомлению отменяет.</summary>
    public void ShutdownComputer(bool restart)
    {
        if (!SystemPower.Shutdown(restart))
        {
            _services.Notify(restart ? "Не удалось назначить перезагрузку" : "Не удалось назначить выключение", Icons.Warning, "warn");
            return;
        }

        _services.Chime("alert");
        _services.Notify(new ToastInfo(
            $"{(restart ? "Перезагрузка" : "Выключение")} через {SystemPower.ShutdownDelay} с — нажмите, чтобы отменить",
            Icons.Power,
            "warn",
            SystemPower.ShutdownDelay,
            CancelShutdown,
            Tag: "shutdown"));
    }

    public void CancelShutdown()
    {
        var cancelled = SystemPower.CancelShutdown();
        _services.Notify(new ToastInfo(cancelled ? "Выключение отменено" : "Отменить не удалось — выполните shutdown /a", Icons.Power, cancelled ? "ok" : "warn", 3, Tag: "shutdown"));
    }

    /// <summary>Очищает корзину. Windows сама спросит подтверждение.</summary>
    public void EmptyRecycleBin()
    {
        if (SystemPower.RecycleBin() is { Items: 0 })
        {
            _services.Notify("Корзина уже пуста", Icons.Delete, "info");
            return;
        }

        Task.Run(() => SystemPower.EmptyRecycleBin(IntPtr.Zero));
    }

    /// <summary>«12 объектов · 340 МБ» — подпись к команде очистки корзины.</summary>
    public static string RecycleBinSummary()
    {
        if (SystemPower.RecycleBin() is not { } bin)
            return "Windows спросит подтверждение";
        if (bin.Items == 0)
            return "Корзина пуста";

        var megabytes = bin.Bytes / 1048576.0;
        var size = megabytes >= 1024 ? $"{megabytes / 1024:0.#} ГБ" : megabytes >= 1 ? $"{megabytes:0} МБ" : $"{bin.Bytes / 1024.0:0} КБ";
        return $"Объектов: {bin.Items} · {size} · Windows спросит подтверждение";
    }

    // ── Перевод ──────────────────────────────────────────────────────────────

    /// <summary>Горячая клавиша: копирует выделенное в активном окне и показывает перевод в острове.</summary>
    public async Task TranslateSelectionAsync()
    {
        if (_selectionBusy)
            return;

        _selectionBusy = true;
        try
        {
            var capture = await ReadSelectionAsync();
            // Буфер не изменился — значит, ничего не было выделено. Открываем переводчик для ручного ввода.
            if (!capture.Changed)
            {
                _window.OpenPinned("translate");
                return;
            }

            var selected = capture.Selected.Trim();
            RestoreClipboardIfUnchanged(capture.Previous, capture.Selected, capture.Sequence);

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
            _selectionBusy = false;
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
        _ = _services.EnsureAppsLoadedAsync();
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

    /// <summary>
    /// Снимок сразу попадает в буфер обмена; при включённом редакторе открывается окно разметки,
    /// иначе PNG кодируется и сохраняется на диск в фоне без блокировки UI-потока.
    /// </summary>
    private void FinishShot(CapturedImage image)
    {
        var bitmap = Ui.Bitmap(image);
        var path = ScreenCapture.NewFileName(_services.CaptureFolder, "Снимок", "png");
        if (_services.Settings.Current.CaptureOpenEditor)
        {
            // Исходный кадр доступен в буфере сразу; финальный размеченный вариант сохранится из редактора.
            _services.CopyImage(bitmap, remember: false);
            var draftPath = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}-{Guid.NewGuid().ToString("N")[..8]}.png");
            new EditorWindow(_services, bitmap, draftPath).Show();
        }
        else
        {
            _services.CopyImage(bitmap);
            _services.Notify(new ToastInfo("Снимок в буфере — нажмите, чтобы разметить", Icons.Crop, "ok", 4, () => new EditorWindow(_services, bitmap, path).Show()));
            _ = SaveShotAsync(image, path);
        }
    }

    private async Task SaveShotAsync(CapturedImage image, string path)
    {
        try
        {
            await Task.Run(() =>
            {
                var png = ScreenCapture.EncodePng(image);
                if (png.Length > 0)
                    File.WriteAllBytes(path, png);
            });
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Application.Current?.Dispatcher.BeginInvoke(() =>
                _services.Notify("Не удалось сохранить снимок: " + ex.Message, Icons.Warning, "warn"));
        }
    }

    /// <summary>Закрепляет снимок поверх окон (или копирует в буфер, если обработчик закрепления не подключён).</summary>
    public void PinCapture(CapturedImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (PinCaptureRequested is { } handler)
        {
            handler(image);
            return;
        }

        var bitmap = Ui.Bitmap(image);
        _services.CopyImage(bitmap);
        _services.Notify(new ToastInfo("Снимок скопирован в буфер", Icons.Pin, "info", 2.8));
    }

    /// <summary>Отправляет снимок в ИИ-чат: вызывает обработчик или копирует картинку, распознаёт текст и открывает чат.</summary>
    public void SendCaptureToAi(CapturedImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (SendCaptureToAiRequested is { } handler)
        {
            handler(image);
            return;
        }

        _ = SendCaptureToAiDefaultAsync(image);
    }

    private async Task SendCaptureToAiDefaultAsync(CapturedImage image)
    {
        try
        {
            var bitmap = Ui.Bitmap(image);
            _services.CopyImage(bitmap, remember: true);
            var text = await OcrReader.ReadAsync(image);
            if (text.Length > 0)
            {
                if (text.Length > 6000)
                    text = text[..6000];
                _window.AskChat("Текст со скриншота (сам снимок также в буфере обмена — можно вставить Ctrl+V):\n\n" + text);
            }
            else
            {
                _window.OpenPinned("chat");
                _services.Notify(new ToastInfo("Снимок в буфере — нажмите Ctrl+V в чате", Icons.Sparkle, "info", 3.6));
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
            _services.Notify("Не удалось отправить снимок в ИИ: " + ex.Message, Icons.Warning, "error");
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

    internal async Task FinishRecordingAsync()
    {
        if (_recordTransition is { IsCompleted: false } transition && !await transition)
            throw new IOException(_services.Recorder.LastError ?? "Не удалось закончить запись.");
        if (_services.IsRecording)
        {
            var path = await _services.Recorder.StopAsync();
            WindowChrome.SetExcludedFromCapture(_window.Hwnd, false);
            if (path is null)
                throw new IOException(_services.Recorder.LastError ?? "Не удалось сохранить запись.");
        }
    }

    private async Task<bool> ToggleRecordAsync()
    {
        var recorder = _services.Recorder;
        if (recorder.IsRecording)
        {
            var path = await recorder.StopAsync();
            WindowChrome.SetExcludedFromCapture(_window.Hwnd, false);
            if (path is null)
            {
                _services.Notify("Запись не сохранилась: " + (recorder.LastError ?? "неизвестная ошибка"), Icons.Warning, "error");
                return false;
            }

            _services.Notify(new ToastInfo("Запись сохранена — нажмите, чтобы открыть папку", Icons.Video, "ok", 5, () => Reveal(path)));
            return true;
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
            return false;
        }

        _services.Notify("Запись идёт. Остановить — той же кнопкой", Icons.Record, "info");
        return true;
    }

    public static void Reveal(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            var trimmed = path.Trim();
            if (HasControlOrQuote(trimmed) || trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
                return;

            var full = Path.GetFullPath(trimmed);
            if (!File.Exists(full) && !Directory.Exists(full))
                return;

            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }

    public static void OpenExternal(string target)
    {
        if (!IsAllowedExternalTarget(target, out var safeTarget))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(safeTarget) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }

    /// <summary>
    /// Разрешает только безопасные схемы (http, https, mailto, ms-settings) и реально существующие
    /// локальные файлы/папки. Блокирует javascript:, ms-msdt:, file://, UNC и произвольные команды.
    /// </summary>
    private static bool IsAllowedExternalTarget(string? target, out string safeTarget)
    {
        safeTarget = "";
        if (string.IsNullOrWhiteSpace(target))
            return false;

        var trimmed = target.Trim();
        foreach (var ch in trimmed)
        {
            if (ch < 32)
                return false;
        }

        if (trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith(@"\\", StringComparison.Ordinal)
            || trimmed.StartsWith("//", StringComparison.Ordinal))
            return false;

        // Локальный путь с буквой диска: открываем только если файл или папка действительно существуют.
        if (trimmed.Length >= 3 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':' && (trimmed[2] == '\\' || trimmed[2] == '/'))
        {
            if (!File.Exists(trimmed) && !Directory.Exists(trimmed))
                return false;
            safeTarget = trimmed;
            return true;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(uri.Host))
                return false;
            safeTarget = uri.AbsoluteUri;
            return true;
        }

        if (uri.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase))
        {
            safeTarget = uri.AbsoluteUri;
            return true;
        }

        if (uri.Scheme.Equals("ms-settings", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Contains('"')
            && !trimmed.Contains(' '))
        {
            safeTarget = trimmed;
            return true;
        }

        return false;
    }

    private static bool HasControlOrQuote(string text)
    {
        foreach (var ch in text)
        {
            if (ch < 32 || ch == '"')
                return true;
        }

        return false;
    }

    // ── Диагностика ──────────────────────────────────────────────────────────

    /// <summary>
    /// Собирает очищенный диагностический отчёт без секретов (без буфера, ссылок календаря и имени пользователя).
    /// </summary>
    public string BuildDiagnosticsReport()
    {
        var sb = new StringBuilder(2048);
        var settings = _services.Settings.Current;
        var dpi = VisualTreeHelper.GetDpi(_window);
        var monitor = ScreenCapture.MonitorAtCursor();
        var media = _services.NowPlaying;
        var conflicts = Hotkeys.FindDuplicates(settings.Hotkeys);

        sb.AppendLine("=== Island Diagnostics ===");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Version: {UpdateService.CurrentVersion}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Runtime: .NET {Environment.Version}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"OS: {RuntimeInformation.OSDescription} ({Environment.OSVersion.Version})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"DPI: window={Math.Round(dpi.PixelsPerInchX)} ({Math.Round(dpi.DpiScaleX * 100)}%), monitor={monitor.Width}x{monitor.Height}@{monitor.Dpi}dpi");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Language: {Strings.Language} (setting={settings.Language})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Theme: {settings.Theme}, Glass: {settings.GlassMode}, PowerSaving: {_services.PowerSaving}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Profile: {_services.CurrentProfile.Id} (autoMeeting={settings.AutoMeetingProfile})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Media: {(media is { HasTrack: true } ? $"{media.SourceName} (playing={media.IsPlaying})" : "none")}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"SettingsLoad: {_services.Settings.LoadResult}, NotificationsSupported: {_services.SystemNotifications.IsSupported}");

        if (conflicts.Count == 0)
        {
            sb.AppendLine("HotkeyConflicts: none");
        }
        else
        {
            sb.AppendLine("HotkeyConflicts:");
            foreach (var (combo, actions) in conflicts)
                sb.AppendLine($"  - {combo}: {string.Join(", ", actions)}");
        }

        sb.AppendLine();
        sb.AppendLine("--- Last 50 log lines (scrubbed) ---");
        var logLines = ReadTailLogLines(50);
        if (logLines.Count == 0)
        {
            sb.AppendLine("(log empty)");
        }
        else
        {
            foreach (var line in logLines)
                sb.AppendLine(ScrubDiagnosticsLine(line));
        }

        return sb.ToString();
    }

    private static List<string> ReadTailLogLines(int maxLines)
    {
        var path = App.LogPath;
        if (!File.Exists(path))
            return [];

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var ring = new Queue<string>(maxLines + 1);
            while (reader.ReadLine() is { } line)
            {
                if (ring.Count == maxLines)
                    ring.Dequeue();
                ring.Enqueue(line);
            }

            return [.. ring];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [$"<failed to read log: {ex.GetType().Name}>"];
        }
    }

    private static string ScrubDiagnosticsLine(string line)
    {
        if (string.IsNullOrEmpty(line))
            return "";

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
            line = line.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);

        line = UrlQueryPattern().Replace(line, "$1?<redacted>");
        return line;
    }

    [GeneratedRegex(@"(https?://[^\s?""'<>]+)\?[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlQueryPattern();
}
