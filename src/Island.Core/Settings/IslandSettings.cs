namespace Island.Core.Settings;

/// <summary>Все настройки острова. Файл лежит в %AppData%\Island\settings.json.</summary>
public sealed class IslandSettings
{
    // ── Внешний вид ──────────────────────────────────────────────────────────

    /// <summary>Цвет свёрнутой пилюли.</summary>
    public string PillColor { get; set; } = "#000000";

    /// <summary>Цвет раскрытой панели.</summary>
    public string PanelColor { get; set; } = "#1C1C1E";

    /// <summary>Акцент: полоса прогресса, текущая строка песни, выделения.</summary>
    public string AccentColor { get; set; } = "#0A84FF";

    /// <summary>Непрозрачность заливки, от 0.45 до 1.</summary>
    public double Opacity { get; set; } = 1;

    /// <summary>Отступ пилюли от верхнего края экрана, логические пиксели.</summary>
    public int TopOffset { get; set; } = 6;

    /// <summary>Фоновая волна на нижней кромке, пока остров «живой».</summary>
    public bool LiquidWave { get; set; } = true;

    /// <summary>hover — раскрывать при наведении, click — только по клику.</summary>
    public string OpenMode { get; set; } = "hover";

    /// <summary>Задержка перед раскрытием при наведении курсора, миллисекунды (60..600).</summary>
    public int HoverOpenDelayMs { get; set; } = 150;

    /// <summary>Раскрывать, когда курсор упёрся в верхний край экрана над пилюлей.</summary>
    public bool EdgeSummon { get; set; } = true;

    public bool HideInFullscreen { get; set; } = true;

    public bool StartWithWindows { get; set; }

    /// <summary>Переезжать на монитор, у верхнего края которого оказался курсор.</summary>
    public bool FollowCursorMonitor { get; set; } = true;

    // ── Персонаж ─────────────────────────────────────────────────────────────

    /// <summary>eyes, drop, moth, cube, cat, ghost, robot или none.</summary>
    public string CharacterId { get; set; } = "eyes";

    public bool CharacterInPill { get; set; } = true;

    // ── Пилюля ───────────────────────────────────────────────────────────────

    public bool PillShowTime { get; set; } = true;

    public bool PillShowWeather { get; set; } = true;

    public bool PillShowMusic { get; set; } = true;

    /// <summary>Показывать системные уведомления Windows в острове.</summary>
    public bool PillShowNotifications { get; set; } = true;

    // ── Вкладка «Главная» ────────────────────────────────────────────────────

    public bool HomeShowLyrics { get; set; } = true;

    public bool HomeShowTools { get; set; } = true;

    public bool HomeShowStrip { get; set; } = true;

    /// <summary>Восемь кнопок сетки, слева направо и сверху вниз.</summary>
    public List<string> HomeTools { get; set; } = [.. DefaultTools];

    /// <summary>Иконки нижней полоски быстрого доступа.</summary>
    public List<string> QuickStrip { get; set; } = [.. DefaultStrip];

    // ── Музыка ───────────────────────────────────────────────────────────────

    public bool LyricsEnabled { get; set; } = true;

    /// <summary>Искать обложку в сети, если плеер её не отдал.</summary>
    public bool OnlineCovers { get; set; } = true;

    /// <summary>Сдвиг текста относительно звука, мс. Плюс — строки загораются позже.</summary>
    public int LyricsOffsetMs { get; set; }

    /// <summary>Опрашивать классические плееры (AIMP/Winamp) при отсутствии SMTC. Выключено по умолчанию.</summary>
    public bool ClassicPlayersEnabled { get; set; }

    // ── Погода ───────────────────────────────────────────────────────────────

    /// <summary>Город для прогноза. Пусто — погода не запрашивается.</summary>
    public string WeatherPlace { get; set; } = "Москва";

    public bool WeatherFahrenheit { get; set; }

    // ── Чат ──────────────────────────────────────────────────────────────────

    /// <summary>Выбранное встроенное приложение чата: gemini или deepseek.</summary>
    public string ChatService { get; set; } = "gemini";

    /// <summary>Автоматически увеличивать высоту чата по мере роста переписки.</summary>
    public bool ChatAutoGrow { get; set; } = true;

    /// <summary>Пользовательская высота чата (0 — автоматически).</summary>
    public int ChatHeight { get; set; }

    // ── Снимки и запись ──────────────────────────────────────────────────────

    /// <summary>Куда складывать снимки и записи. Пусто — «Изображения\Island».</summary>
    public string CaptureFolder { get; set; } = "";

    /// <summary>После снимка открывать редактор с разметкой.</summary>
    public bool CaptureOpenEditor { get; set; } = true;

    public bool RecordSystemAudio { get; set; } = true;

    public bool RecordMicrophone { get; set; }

    public int RecordFps { get; set; } = 30;

    /// <summary>Не показывать сам остров на записи экрана.</summary>
    public bool RecordHideIsland { get; set; } = true;

    // ── Буфер обмена ─────────────────────────────────────────────────────────

    public bool ClipboardHistory { get; set; } = true;

    public int ClipboardLimit { get; set; } = 300;

    /// <summary>Шифровать текстовые записи буфера обмена через Windows DPAPI.</summary>
    public bool ClipboardEncrypt { get; set; } = true;

    /// <summary>Через сколько дней автоматически удалять незакреплённые записи буфера (0 — не удалять).</summary>
    public int ClipboardTtlDays { get; set; } = 30;

    /// <summary>Временная пауза записи истории буфера обмена.</summary>
    public bool ClipboardPaused { get; set; }

    /// <summary>После копирования текста предлагать действия ИИ: перевести, исправить, сократить.</summary>
    public bool ClipboardAiHint { get; set; } = true;

    // ── Быстрые действия ─────────────────────────────────────────────────────

    /// <summary>
    /// Глобальные горячие клавиши: Ctrl+Alt+↑/↓ громкость, Ctrl+Alt+PgUp/PgDn яркость,
    /// Ctrl+Alt+A аудиоустройство, Ctrl+Alt+T перевод выделенного, Ctrl+Alt+M голосовая заметка.
    /// </summary>
    public bool QuickHotkeys { get; set; } = true;

    /// <summary>Колесо мыши над пилюлей и шапкой панели меняет громкость.</summary>
    public bool WheelVolume { get; set; } = true;

    /// <summary>Жесты: провести по пилюле или шапке панели с зажатой кнопкой мыши.</summary>
    public bool Gestures { get; set; } = true;

    /// <summary>Пилюля пульсирует в такт музыке.</summary>
    public bool BeatPulse { get; set; } = true;

    public double BeatStrength { get; set; } = 1;

    /// <summary>Стекло: полупрозрачный остров с размытием того, что под ним.</summary>
    public bool GlassMode { get; set; }

    /// <summary>«Не беспокоить»: остров молчит о фоновом и показывает только важное.</summary>
    public bool FocusMode { get; set; }

    /// <summary>Активный профиль фокуса: default, work, meeting, gaming или presentation.</summary>
    public string ActiveProfile { get; set; } = Focus.FocusProfiles.DefaultId;

    /// <summary>Автоматически включать профиль «Созвон», когда активируется микрофон или камера.</summary>
    public bool AutoMeetingProfile { get; set; }

    /// <summary>Язык интерфейса: ru, en или auto (по системе).</summary>
    public string Language { get; set; } = "ru";

    /// <summary>Загрузка процессора и памяти в свёрнутой пилюле.</summary>
    public bool PillShowStats { get; set; }

    /// <summary>Ближайшее событие календаря в пилюле, когда до него меньше часа.</summary>
    public bool PillShowNextEvent { get; set; } = true;

    // ── Перевод, календарь, загрузки, виджеты ────────────────────────────────

    /// <summary>На какой язык переводить.</summary>
    public string TranslateTo { get; set; } = "ru";

    /// <summary>На какой язык переводить текст, который уже на основном языке.</summary>
    public string TranslateAlt { get; set; } = "en";

    /// <summary>Адреса календарей в формате iCal (.ics), через пробел или с новой строки.</summary>
    public string CalendarFeeds { get; set; } = "";

    /// <summary>Показывать загрузки Steam.</summary>
    public bool WatchSteam { get; set; } = true;

    /// <summary>Веб-интерфейс qBittorrent. Пусто — торренты не отслеживаются (выключено по умолчанию).</summary>
    public string TorrentAddress { get; set; } = "";

    /// <summary>Блоки страницы «Виджеты» в порядке показа.</summary>
    public List<WidgetSettings> Widgets { get; set; } = WidgetSettings.Defaults();

    // ── Тема и звуки ─────────────────────────────────────────────────────────

    /// <summary>dark, light или system — как приложения Windows.</summary>
    public string Theme { get; set; } = "dark";

    /// <summary>Цвет свёрнутой пилюли в светлой теме.</summary>
    public string LightPillColor { get; set; } = "#FFFFFF";

    /// <summary>Цвет раскрытой панели в светлой теме.</summary>
    public string LightPanelColor { get; set; } = "#F2F2F7";

    /// <summary>Тихие звуки интерфейса: раскрытие, уведомление, сработавший таймер.</summary>
    public bool UiSounds { get; set; } = true;

    /// <summary>Громкость звуков интерфейса, 0..1.</summary>
    public double SoundVolume { get; set; } = 0.35;

    // ── Положение и размер ───────────────────────────────────────────────────

    /// <summary>left, center или right — у какого края стоит остров.</summary>
    public string Position { get; set; } = "center";

    /// <summary>Отступ от бокового края экрана, если остров стоит слева или справа.</summary>
    public int SideMargin { get; set; } = 16;

    /// <summary>small, medium или large — высота пилюли и размер её содержимого.</summary>
    public string PillSize { get; set; } = "medium";

    /// <summary>Имена процессов (без .exe), пока активно окно которых остров прячется.</summary>
    public List<string> HiddenApps { get; set; } = [];

    // ── Энергосбережение ─────────────────────────────────────────────────────

    /// <summary>auto — от батареи, on — всегда, off — никогда.</summary>
    public string PowerSaver { get; set; } = "auto";

    // ── Помодоро ─────────────────────────────────────────────────────────────

    public int PomodoroWork { get; set; } = 25;

    public int PomodoroShortBreak { get; set; } = 5;

    public int PomodoroLongBreak { get; set; } = 15;

    /// <summary>Через сколько рабочих отрезков длинный перерыв.</summary>
    public int PomodoroRounds { get; set; } = 4;

    // ── Программы и микрофон ─────────────────────────────────────────────────

    /// <summary>Программы в нижней полоске панели, до шести.</summary>
    public List<PinnedApp> PinnedApps { get; set; } = [];

    /// <summary>Сообщать, какая программа включила микрофон или камеру.</summary>
    public bool MicAppNames { get; set; } = true;

    // ── Батарея и «Не спать» ─────────────────────────────────────────────────

    /// <summary>Сообщать о батарее: мало заряда, подключена зарядка, зарядилась.</summary>
    public bool BatteryAlerts { get; set; } = true;

    /// <summary>При каком заряде предупреждать, что его мало, проценты.</summary>
    public int BatteryLowLevel { get; set; } = 20;

    /// <summary>При каком заряде сообщать «заряжено», проценты. 80 — чтобы беречь батарею.</summary>
    public int BatteryChargedLevel { get; set; } = 100;

    /// <summary>В режиме «Не спать» не гаснет и экран. Выключено — не засыпает только компьютер.</summary>
    public bool AwakeKeepDisplay { get; set; } = true;

    /// <summary>Напоминать дать глазам отдохнуть после долгой работы без перерыва.</summary>
    public bool EyeBreaks { get; set; }

    /// <summary>Через сколько минут работы без перерыва напоминать.</summary>
    public int EyeBreakMinutes { get; set; } = 20;

    /// <summary>В какую валюту пересчитывать сумму без указанной цели («100 usd»). Код ISO.</summary>
    public string HomeCurrency { get; set; } = "RUB";

    // ── Горячие клавиши ──────────────────────────────────────────────────────

    /// <summary>Действие → сочетание вида «Ctrl+Alt+Up». Пустое значение — без сочетания.</summary>
    public Dictionary<string, string> Hotkeys { get; set; } = DefaultHotkeys();

    public static Dictionary<string, string> DefaultHotkeys() => new()
    {
        ["command"] = "Alt+Space",
        ["quit"] = "Ctrl+Alt+Shift+Q",
        ["volume-up"] = "Ctrl+Alt+Up",
        ["volume-down"] = "Ctrl+Alt+Down",
        ["brightness-up"] = "Ctrl+Alt+PageUp",
        ["brightness-down"] = "Ctrl+Alt+PageDown",
        ["audio"] = "Ctrl+Alt+A",
        ["translate"] = "Ctrl+Alt+T",
        ["voice"] = "Ctrl+Alt+M"
    };

    // ── Обновления ───────────────────────────────────────────────────────────

    public bool AutoUpdate { get; set; } = true;

    /// <summary>
    /// Адрес манифеста {"version":"1.2.0","url":"…","sha256":"…","signature":"…"} либо репозиторий GitHub «владелец/имя».
    /// Подпись обязательна в обоих случаях.
    /// </summary>
    public string UpdateFeed { get; set; } = "";

    public static readonly string[] DefaultTools = ["region", "screen", "ocr", "qr", "picker", "plain", "record", "command"];

    public static readonly string[] DefaultStrip = ["notes", "timers", "calendar", "control", "widgets"];

    public void Clamp()
    {
        if (double.IsNaN(Opacity) || double.IsInfinity(Opacity))
            Opacity = 1;

        BeatStrength = double.IsFinite(BeatStrength) ? Math.Clamp(BeatStrength, 0.25, 1.5) : 1;
        Opacity = Math.Clamp(Opacity, 0.45, 1);
        TopOffset = Math.Clamp(TopOffset, 0, 40);
        HoverOpenDelayMs = Math.Clamp(HoverOpenDelayMs, 60, 600);
        RecordFps = Math.Clamp(RecordFps, 10, 60);
        ClipboardLimit = Math.Clamp(ClipboardLimit, 20, 2000);
        ClipboardTtlDays = Math.Clamp(ClipboardTtlDays, 0, 365);
        LyricsOffsetMs = Math.Clamp(LyricsOffsetMs, -5000, 5000);

        PillColor = ValidHex(PillColor, "#000000");
        PanelColor = ValidHex(PanelColor, "#1C1C1E");
        AccentColor = ValidHex(AccentColor, "#0A84FF");
        if (OpenMode is not ("hover" or "click"))
            OpenMode = "hover";
        if (ChatService is not ("gemini" or "deepseek"))
            ChatService = "gemini";
        if (ChatHeight != 0)
            ChatHeight = Math.Clamp(ChatHeight, 340, 780);

        CharacterId = string.IsNullOrWhiteSpace(CharacterId) ? "eyes" : CharacterId.Trim();
        WeatherPlace ??= "";
        CaptureFolder ??= "";
        UpdateFeed ??= "";

        Language = (Language ?? "ru").Trim().ToLowerInvariant();
        if (Language is not ("ru" or "en" or "auto"))
            Language = "ru";

        ActiveProfile = (ActiveProfile ?? Focus.FocusProfiles.DefaultId).Trim().ToLowerInvariant();
        if (!Focus.FocusProfiles.IsKnown(ActiveProfile))
            ActiveProfile = Focus.FocusProfiles.DefaultId;

        HomeTools ??= [.. DefaultTools];
        HomeTools = HomeTools
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .Take(8)
            .ToList();
        if (HomeTools.Count == 0)
            HomeTools = [.. DefaultTools];

        QuickStrip ??= [.. DefaultStrip];
        QuickStrip = QuickStrip
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToList();

        if (string.IsNullOrWhiteSpace(TranslateTo))
            TranslateTo = "ru";
        if (string.IsNullOrWhiteSpace(TranslateAlt))
            TranslateAlt = "en";
        CalendarFeeds ??= "";
        TorrentAddress ??= "";
        Widgets ??= WidgetSettings.Defaults();
        Widgets.RemoveAll(widget => widget is null || string.IsNullOrWhiteSpace(widget.Type));
        if (Widgets.Count > 12)
            Widgets = Widgets.Take(12).ToList();

        if (Theme is not ("dark" or "light" or "system"))
            Theme = "dark";
        LightPillColor = ValidHex(LightPillColor, "#FFFFFF");
        LightPanelColor = ValidHex(LightPanelColor, "#F2F2F7");
        if (double.IsNaN(SoundVolume) || double.IsInfinity(SoundVolume))
            SoundVolume = 0.35;
        SoundVolume = Math.Clamp(SoundVolume, 0, 1);

        if (Position is not ("left" or "center" or "right"))
            Position = "center";
        SideMargin = Math.Clamp(SideMargin, 0, 400);
        if (PillSize is not ("small" or "medium" or "large"))
            PillSize = "medium";
        HiddenApps ??= [];
        HiddenApps = HiddenApps
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(40)
            .ToList();

        if (PowerSaver is not ("auto" or "on" or "off"))
            PowerSaver = "auto";

        PomodoroWork = Math.Clamp(PomodoroWork, 1, 180);
        PomodoroShortBreak = Math.Clamp(PomodoroShortBreak, 1, 60);
        PomodoroLongBreak = Math.Clamp(PomodoroLongBreak, 1, 90);
        PomodoroRounds = Math.Clamp(PomodoroRounds, 1, 12);

        PinnedApps ??= [];
        PinnedApps.RemoveAll(app => app is null || string.IsNullOrWhiteSpace(app.ShellId));
        if (PinnedApps.Count > MaxPinnedApps)
            PinnedApps = PinnedApps.Take(MaxPinnedApps).ToList();

        Hotkeys ??= DefaultHotkeys();
        SanitizeHotkeys(Hotkeys);

        BatteryLowLevel = Math.Clamp(BatteryLowLevel, 11, 50);
        BatteryChargedLevel = Math.Clamp(BatteryChargedLevel, 60, 100);
        EyeBreakMinutes = Math.Clamp(EyeBreakMinutes, 5, 120);
        HomeCurrency = (HomeCurrency ?? "").Trim().ToUpperInvariant();
        if (HomeCurrency.Length != 3 || !HomeCurrency.All(char.IsAsciiLetterUpper))
            HomeCurrency = "RUB";
    }

    private static string ValidHex(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;

        var trimmed = value.Trim();
        if (trimmed[0] != '#' || (trimmed.Length != 7 && trimmed.Length != 9))
            return fallback;

        for (var i = 1; i < trimmed.Length; i++)
        {
            if (!char.IsAsciiHexDigit(trimmed[i]))
                return fallback;
        }

        return trimmed;
    }

    /// <summary>Убирает одиночные клавиши без Ctrl/Alt/Win (кроме F1–F24 и медиа-клавиш), чтобы не ломать обычный ввод.</summary>
    private static void SanitizeHotkeys(Dictionary<string, string> hotkeys)
    {
        List<string>? toRemove = null;
        foreach (var (action, combo) in hotkeys)
        {
            if (string.IsNullOrWhiteSpace(action) || !IsSafeHotkey(combo))
            {
                toRemove ??= [];
                toRemove.Add(action);
            }
        }

        if (toRemove is null)
            return;

        foreach (var key in toRemove)
            hotkeys.Remove(key);
    }

    private static bool IsSafeHotkey(string? combo)
    {
        if (string.IsNullOrWhiteSpace(combo))
            return false;

        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return false;

        var strongModifier = false;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var mod = parts[i].ToLowerInvariant();
            switch (mod)
            {
                case "ctrl" or "control" or "alt" or "win" or "windows":
                    strongModifier = true;
                    break;
                case "shift":
                    break;
                default:
                    return false;
            }
        }

        var key = parts[^1];
        if (strongModifier)
            return key.Length > 0;

        // Без Ctrl/Alt/Win разрешены только функциональные F1–F24 и мультимедийные клавиши.
        if (key.Length is 2 or 3 && (key[0] is 'F' or 'f')
            && int.TryParse(key.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var fNumber)
            && fNumber is >= 1 and <= 24)
            return true;

        return key.Equals("MediaPlayPause", StringComparison.OrdinalIgnoreCase)
            || key.Equals("MediaNextTrack", StringComparison.OrdinalIgnoreCase)
            || key.Equals("MediaPreviousTrack", StringComparison.OrdinalIgnoreCase)
            || key.Equals("MediaStop", StringComparison.OrdinalIgnoreCase)
            || key.Equals("VolumeUp", StringComparison.OrdinalIgnoreCase)
            || key.Equals("VolumeDown", StringComparison.OrdinalIgnoreCase)
            || key.Equals("VolumeMute", StringComparison.OrdinalIgnoreCase)
            || key.Equals("LaunchApplication1", StringComparison.OrdinalIgnoreCase)
            || key.Equals("LaunchApplication2", StringComparison.OrdinalIgnoreCase);
    }

    public const int MaxPinnedApps = 6;

    /// <summary>Тема, которая действует сейчас: для «system» решает Windows.</summary>
    public bool IsLight(bool windowsDark) => Theme switch
    {
        "light" => true,
        "system" => !windowsDark,
        _ => false
    };
}

/// <summary>Программа в нижней полоске панели.</summary>
public sealed class PinnedApp
{
    public string Name { get; set; } = "";

    /// <summary>Имя внутри shell:AppsFolder либо путь к файлу или ярлыку.</summary>
    public string ShellId { get; set; } = "";

    public bool InAppsFolder { get; set; }
}

/// <summary>Один блок страницы «Виджеты».</summary>
public sealed class WidgetSettings
{
    /// <summary>system, temp, weather, clock, battery, event, crypto, json или note.</summary>
    public string Type { get; set; } = "";

    /// <summary>
    /// Параметр блока: монета для crypto, часовой пояс для clock, текст для note,
    /// «Название | адрес | путь» для json.
    /// </summary>
    public string Param { get; set; } = "";

    public static List<WidgetSettings> Defaults() =>
    [
        new() { Type = "system" },
        new() { Type = "weather" },
        new() { Type = "event" },
        new() { Type = "crypto", Param = "bitcoin" }
    ];
}
