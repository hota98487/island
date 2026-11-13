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

    /// <summary>Стекло: полупрозрачный остров с размытием того, что под ним.</summary>
    public bool GlassMode { get; set; }

    /// <summary>«Не беспокоить»: остров молчит о фоновом и показывает только важное.</summary>
    public bool FocusMode { get; set; }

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

    /// <summary>Веб-интерфейс qBittorrent. Пусто — торренты не отслеживаются.</summary>
    public string TorrentAddress { get; set; } = "http://localhost:8080";

    /// <summary>Блоки страницы «Виджеты» в порядке показа.</summary>
    public List<WidgetSettings> Widgets { get; set; } = WidgetSettings.Defaults();

    // ── Обновления и лицензия ────────────────────────────────────────────────

    public bool AutoUpdate { get; set; } = true;

    /// <summary>
    /// Адрес манифеста {"version":"1.2.0","url":"…","sha256":"…"} либо репозиторий GitHub «владелец/имя».
    /// </summary>
    public string UpdateFeed { get; set; } = "";

    public string LicenseKey { get; set; } = "";

    public static readonly string[] DefaultTools = ["region", "screen", "ocr", "qr", "picker", "plain", "record", "command"];

    public static readonly string[] DefaultStrip = ["clipboard", "shelf", "notes", "timers", "calendar", "weather", "control", "widgets", "settings"];

    public void Clamp()
    {
        if (double.IsNaN(Opacity) || double.IsInfinity(Opacity))
            Opacity = 1;

        Opacity = Math.Clamp(Opacity, 0.45, 1);
        TopOffset = Math.Clamp(TopOffset, 0, 40);
        RecordFps = Math.Clamp(RecordFps, 10, 60);
        ClipboardLimit = Math.Clamp(ClipboardLimit, 20, 2000);
        LyricsOffsetMs = Math.Clamp(LyricsOffsetMs, -5000, 5000);

        if (string.IsNullOrWhiteSpace(PillColor))
            PillColor = "#000000";
        if (string.IsNullOrWhiteSpace(PanelColor))
            PanelColor = "#1C1C1E";
        if (string.IsNullOrWhiteSpace(AccentColor))
            AccentColor = "#0A84FF";
        if (OpenMode is not ("hover" or "click"))
            OpenMode = "hover";
        if (ChatService is not ("gemini" or "deepseek"))
            ChatService = "gemini";
        if (ChatHeight != 0)
            ChatHeight = Math.Clamp(ChatHeight, 340, 780);

        HomeTools ??= [.. DefaultTools];
        QuickStrip ??= [.. DefaultStrip];
        if (HomeTools.Count == 0)
            HomeTools = [.. DefaultTools];
        if (HomeTools.Count > 8)
            HomeTools = HomeTools.Take(8).ToList();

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
    }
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
