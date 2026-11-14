using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Island.App.Controls;
using Island.Core.Activities;
using Island.Core.Focus;
using Island.Core.Media;
using Island.Core.Settings;
using Island.Core.State;
using Island.Platform.Agents;
using Island.Platform.Audio;
using Island.Platform.Calendar;
using Island.Platform.Capture;
using Island.Platform.Downloads;
using Island.Platform.Status;
using Island.Platform.Translate;
using Island.Platform.Widgets;
using Island.Platform.Lyrics;
using Island.Platform.Media;
using Island.Platform.Network;
using Island.Platform.Notifications;
using Island.Platform.Privacy;
using Island.Platform.Shelf;
using Island.Platform.Shell;
using Island.Platform.Storage;
using Island.Platform.Update;
using Island.Platform.Weather;
using Microsoft.Win32;

namespace Island.App.Host;

/// <summary>Уведомление в пилюле: «Скопировано», сработавшее напоминание, готовая запись.</summary>
/// <param name="Kind">ok, info, warn или error — задаёт цвет значка.</param>
/// <param name="Click">Что сделать, если по уведомлению щёлкнули.</param>
/// <param name="Tag">Уведомления с одной меткой не выстраиваются в очередь, а заменяют друг друга (громкость, яркость).</param>
/// <param name="Level">0..1 — рядом с текстом рисуется шкала.</param>
/// <param name="Ambient">Фоновое уведомление, о котором пользователь не просил: в режиме «Не беспокоить» не показывается.</param>
public sealed record ToastInfo(
    string Text,
    string Glyph = Icons.Check,
    string Kind = "ok",
    double Seconds = 2.4,
    Action? Click = null,
    System.Windows.Media.Color? Swatch = null,
    string? Tag = null,
    double? Level = null,
    bool Ambient = false);

/// <summary>
/// Собирает модули острова в одном месте: хранилище, музыка, погода, чат, захват, лицензия.
/// Окна получают отсюда всё нужное и ни один сервис не создают сами.
/// </summary>
public sealed class IslandServices : IDisposable
{
    private readonly DispatcherTimer _poll;
    private readonly DispatcherTimer _slow;
    private bool _suppressClipboard;
    private string? _pendingUpdate;
    private int _pollCount;
    private volatile bool _vpnBusy;
    private volatile bool _statsBusy;
    private long _selfCopyUntil;
    private string _calendarFeeds = "";
    private readonly HashSet<string> _announcedEvents = [];
    private readonly SystemStats _stats = new();

    public IslandServices(SettingsStore settings)
    {
        Settings = settings;
        Database = new IslandDatabase();
        Values = new KeyValueStore(Database);
        Clips = new ClipboardStore(Database) { Limit = settings.Current.ClipboardLimit };
        Notes = new NoteStore(Database);
        Snippets = new SnippetStore(Database);
        Reminders = new ReminderStore(Database);
        Shelf = new ShelfStore(Database);
        Lyrics = new LyricsService(Database);
        Media = new MediaHub(new SmtcSource(), new AimpSource(), new WinampSource(), new CoverFinder()) { OnlineCovers = settings.Current.OnlineCovers };
        Downloads = new DownloadWatcher();
        Privacy = new PrivacyWatch();
        SystemNotifications = new SystemNotificationWatch();
        Vpn = new VpnWatch();
        Volume = new EndpointVolume();
        Apps = new AppCatalog();
        WeatherClient = new WeatherClient();
        Recorder = new ScreenRecorder();
        Agents = new AgentWatch();
        Updates = new UpdateService();
        License = new LicenseService(Values, settings);
        Translator = new Translator();
        Calendar = new CalendarService();
        Steam = new SteamWatcher();
        Torrents = new TorrentWatcher { Address = settings.Current.TorrentAddress };
        Widgets = new WidgetData();
        Pomodoro = new Pomodoro
        {
            Durations = phase => TimeSpan.FromMinutes(phase switch
            {
                PomodoroPhase.Work => Settings.Current.PomodoroWork,
                PomodoroPhase.ShortBreak => Settings.Current.PomodoroShortBreak,
                PomodoroPhase.LongBreak => Settings.Current.PomodoroLongBreak,
                _ => 0
            }),
            Rounds = settings.Current.PomodoroRounds
        };
        _calendarFeeds = settings.Current.CalendarFeeds;

        Hub = new ActivityHub();
        Hub.Add(Media);
        Hub.Add(Downloads);
        Hub.Add(Steam);
        Hub.Add(Torrents);
        Hub.Add(Reminders);
        Hub.Add(Recorder);
        Hub.Add(Pomodoro);
        State = new IslandStateController();

        Reminders.Due += entry =>
        {
            Chime("alert");
            Notify(new ToastInfo(entry.Text, Icons.Bell, "warn", 9));
        };

        // Какая программа включила микрофон или камеру. Первые секунды после запуска молчим:
        // иначе уже работающие программы «включились» бы все разом.
        Privacy.Started += (app, microphone) =>
        {
            if (!Settings.Current.MicAppNames || Demo || App.Offscreen || _pollCount < 4)
                return;

            Notify(new ToastInfo($"{(microphone ? "Микрофон" : "Камера")}: {app}", microphone ? Icons.Microphone : Icons.Camera, "warn", 3.6, Tag: "privacy"));
        };

        Pomodoro.PhaseFinished += (finished, next) =>
        {
            Chime(next == PomodoroPhase.Work ? "alert" : "success");
            var minutes = (int)Math.Round(Pomodoro.Length.TotalMinutes);
            var text = finished == PomodoroPhase.Work
                ? $"Фокус завершён — {Core.Focus.Pomodoro.Describe(next).ToLowerInvariant()} {minutes} мин"
                : $"Перерыв окончен — снова фокус на {minutes} мин";
            Notify(new ToastInfo(text, Icons.Focus, finished == PomodoroPhase.Work ? "ok" : "info", 6, PomodoroClicked));
        };

        SystemNotifications.Received += toast =>
        {
            if (!Settings.Current.PillShowNotifications || Demo || App.Offscreen)
                return;

            var prefix = toast.AppName.Length > 0 ? toast.AppName + " · " : "";
            var content = toast.Body.Length > 0 ? $"{toast.Title} — {toast.Body}" : toast.Title;
            var line = prefix + content;
            if (line.Length > 92)
                line = line[..92].TrimEnd() + "…";

            Application.Current?.Dispatcher.BeginInvoke(() => Notify(new ToastInfo(line, Icons.Bell, "info", 4.2, Ambient: true)));
        };

        _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _poll.Tick += (_, _) => Poll();
        _slow = new DispatcherTimer { Interval = TimeSpan.FromMinutes(20) };
        _slow.Tick += (_, _) => SlowPoll();
        settings.Changed += OnSettingsChanged;
    }

    public SettingsStore Settings { get; }
    public IslandDatabase Database { get; }
    public KeyValueStore Values { get; }
    public ClipboardStore Clips { get; }
    public NoteStore Notes { get; }
    public SnippetStore Snippets { get; }
    public ReminderStore Reminders { get; }
    public ShelfStore Shelf { get; }
    public LyricsService Lyrics { get; }
    public MediaHub Media { get; }
    public DownloadWatcher Downloads { get; }
    public PrivacyWatch Privacy { get; }
    public SystemNotificationWatch SystemNotifications { get; }
    public VpnWatch Vpn { get; }
    public EndpointVolume Volume { get; }
    public AppCatalog Apps { get; }
    public WeatherClient WeatherClient { get; }
    public ScreenRecorder Recorder { get; }
    public AgentWatch Agents { get; }
    public UpdateService Updates { get; }
    public LicenseService License { get; }
    public Translator Translator { get; }
    public CalendarService Calendar { get; }
    public SteamWatcher Steam { get; }
    public TorrentWatcher Torrents { get; }
    public WidgetData Widgets { get; }
    public Pomodoro Pomodoro { get; }

    /// <summary>Что сделать по щелчку на уведомлении помодоро — окно открывает страницу таймера.</summary>
    public Action? PomodoroClicked { get; set; }
    public ActivityHub Hub { get; }
    public IslandStateController State { get; }

    /// <summary>Последний прогноз. null, пока он не загружен или город не задан.</summary>
    public WeatherReport? Weather { get; private set; }

    /// <summary>Истина — остров показывает учебные данные вместо настоящих (для превью и проверки).</summary>
    public bool Demo { get; private set; }

    /// <summary>Подменный трек демо-режима.</summary>
    public MediaSnapshot? DemoTrack { get; private set; }

    public event Action? WeatherChanged;

    public event Action<ToastInfo>? Notified;

    /// <summary>Раз в секунду: часы, таймеры, индикаторы.</summary>
    public event Action? Ticked;

    /// <summary>Пользователь скопировал текст в другой программе (не сам остров положил его в буфер).</summary>
    public event Action<string>? TextCopied;

    /// <summary>Загрузка процессора, памяти и видеокарты. Обновляется, пока кто-то на неё смотрит.</summary>
    public StatsSnapshot Stats => _stats.Current;

    /// <summary>Сколько открытых страниц сейчас показывают статистику системы.</summary>
    public int StatsWatchers { get; set; }

    /// <summary>Истина — этот экземпляр проверочный: у него своя папка данных, общие настройки Windows он не трогает.</summary>
    public static bool Isolated { get; } = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ISLAND_DATA_DIR"));

    /// <summary>Режим энергосбережения: остров реже рисует кадры и не колышет кромку без дела.</summary>
    public bool PowerSaving { get; private set; }

    public event Action? PowerSavingChanged;

    /// <summary>Скачанное обновление ждёт перезапуска.</summary>
    public bool UpdateReady => _pendingUpdate is not null;

    public string CaptureFolder => ScreenCapture.OutputFolder(Settings.Current.CaptureFolder);

    public void Start()
    {
        ApplyStartup(Settings.Current.StartWithWindows);
        _ = Media.StartAsync();
        _ = Apps.LoadAsync();
        // Проверочный экземпляр не запрашивает у Windows доступ к уведомлениям.
        if (!App.Offscreen)
            _ = SystemNotifications.StartAsync();
        LoadCachedWeather();
        Poll();
        _poll.Start();
        _slow.Start();
        _ = RefreshWeatherAsync();
        _ = Calendar.RefreshAsync(Settings.Current.CalendarFeeds);
        _ = CheckUpdateLaterAsync();
    }

    public void Notify(ToastInfo toast)
    {
        // «Не беспокоить»: фоновое молчит, ответы на действия пользователя и важное показываются.
        if (toast.Ambient && Settings.Current.FocusMode)
            return;

        Notified?.Invoke(toast);
    }

    public void Notify(string text, string glyph = Icons.Check, string kind = "ok") => Notify(new ToastInfo(text, glyph, kind));

    /// <summary>Текущий трек: настоящий либо учебный.</summary>
    public MediaSnapshot? NowPlaying => Demo ? DemoTrack : Media.Now;

    public void EnableDemo()
    {
        Demo = true;
        DemoTrack = new MediaSnapshot
        {
            SourceId = "demo",
            SourceName = "Демо",
            Title = "Bohemian Rhapsody",
            Artist = "Queen",
            Album = "A Night at the Opera",
            Duration = TimeSpan.FromSeconds(355),
            Position = TimeSpan.FromSeconds(58),
            PositionStamp = DateTime.UtcNow,
            IsPlaying = true,
            CanSeek = true
        };
        _ = LoadDemoCoverAsync();
        Media.RaiseChanged();
    }

    // ── Управление плеером ───────────────────────────────────────────────────

    public Task PlayPauseAsync()
    {
        if (!Demo)
            return Media.PlayPauseAsync();

        if (DemoTrack is { } track)
            DemoTrack = track with { IsPlaying = !track.IsPlaying, Position = track.PositionNow(), PositionStamp = DateTime.UtcNow };
        Media.RaiseChanged();
        return Task.CompletedTask;
    }

    public Task NextAsync() => Demo ? Task.CompletedTask : Media.NextAsync();

    public Task PreviousAsync() => Demo ? SeekAsync(TimeSpan.Zero) : Media.PreviousAsync();

    public Task SeekAsync(TimeSpan position)
    {
        if (!Demo)
            return Media.SeekAsync(position);

        if (DemoTrack is { } track)
            DemoTrack = track with { Position = position, PositionStamp = DateTime.UtcNow };
        Media.RaiseChanged();
        return Task.CompletedTask;
    }

    // ── Буфер обмена ─────────────────────────────────────────────────────────

    /// <summary>Вызывается окном, когда система сообщила о новом содержимом буфера.</summary>
    public async void CaptureClipboard()
    {
        if (_suppressClipboard || !Settings.Current.ClipboardHistory)
            return;

        // Буфер может быть занят программой, которая в него пишет, — пробуем несколько раз.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                var data = Clipboard.GetDataObject();
                if (data is null)
                    return;

                // Менеджеры паролей помечают секреты — такие записи в историю не идут.
                if (data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing") || data.GetDataPresent("Clipboard Viewer Ignore"))
                    return;

                if (data.GetDataPresent(DataFormats.UnicodeText) || data.GetDataPresent(DataFormats.Text))
                {
                    if (Clipboard.GetText() is { Length: > 0 } text)
                    {
                        Clips.AddText(text);
                        if (Environment.TickCount64 > _selfCopyUntil)
                            TextCopied?.Invoke(text);
                    }

                    return;
                }

                if (Clipboard.ContainsImage() && Clipboard.GetImage() is BitmapSource source)
                {
                    source.Freeze();
                    var png = await Task.Run(() => Ui.EncodePng(source));
                    Clips.AddImage(png);
                }

                return;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
            {
                await Task.Delay(40);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                return;
            }
        }
    }

    /// <summary>Кладёт текст в буфер. <paramref name="remember"/> = false не даёт записи попасть в историю.</summary>
    public bool CopyText(string text, bool remember = true)
    {
        return WithClipboard(() => Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, text), true), remember);
    }

    public bool CopyImage(BitmapSource image, bool remember = true)
    {
        return WithClipboard(() => Clipboard.SetImage(image), remember);
    }

    /// <summary>Возвращает запись истории в буфер и вставляет её в окно, которое было активным.</summary>
    public void Paste(ClipboardEntry entry, IntPtr target)
    {
        var ok = entry.Kind == "image" && Ui.ImageFile(entry.ImagePath) is { } bitmap
            ? CopyImage(bitmap, remember: false)
            : CopyText(entry.Text ?? "", remember: false);
        if (!ok)
            return;

        if (target != IntPtr.Zero)
            ForegroundTracker.Activate(target);
        TextPaster.SendPasteSoon();
    }

    /// <summary>Вставляет текст в окно, которое было активным до острова (шаблоны текста).</summary>
    public void PasteText(string text, IntPtr target)
    {
        if (!CopyText(text, remember: false))
            return;

        if (target != IntPtr.Zero)
            ForegroundTracker.Activate(target);
        TextPaster.SendPasteSoon();
    }

    /// <summary>Текст из буфера обмена или null, если буфер занят или там не текст.</summary>
    public static string? ClipboardText()
    {
        try
        {
            return Clipboard.ContainsText() ? Clipboard.GetText() : null;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return null;
        }
    }

    private bool WithClipboard(Action write, bool remember)
    {
        _suppressClipboard = !remember;
        _selfCopyUntil = Environment.TickCount64 + 700;
        try
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    write();
                    return true;
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or System.Runtime.InteropServices.ExternalException)
                {
                    Thread.Sleep(30);
                }
            }

            return false;
        }
        finally
        {
            // Сообщение об изменении буфера придёт чуть позже — флаг снимаем с задержкой.
            if (!remember)
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => _suppressClipboard = false));
        }
    }

    // ── Погода ───────────────────────────────────────────────────────────────

    public async Task RefreshWeatherAsync()
    {
        var place = Settings.Current.WeatherPlace;
        if (string.IsNullOrWhiteSpace(place))
        {
            Weather = null;
            WeatherChanged?.Invoke();
            return;
        }

        try
        {
            var report = await WeatherClient.LoadAsync(place, Settings.Current.WeatherFahrenheit);
            if (report is null)
                return;

            Weather = report;
            Values.Set("weather", JsonSerializer.Serialize(report));
            WeatherChanged?.Invoke();
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // Нет сети — остаётся прошлый прогноз.
        }
    }

    private void LoadCachedWeather()
    {
        try
        {
            if (Values.Get("weather") is { } json && JsonSerializer.Deserialize<WeatherReport>(json) is { } report && DateTime.Now - report.Fetched < TimeSpan.FromHours(3))
                Weather = report;
        }
        catch (JsonException)
        {
        }
    }

    // ── Автозапуск и обновления ──────────────────────────────────────────────

    public static void ApplyStartup(bool enabled)
    {
        // Запись автозапуска одна на пользователя: проверочный экземпляр со своими настройками её не трогает.
        if (Isolated)
            return;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key is null)
                return;
            if (enabled && Environment.ProcessPath is { } path)
                key.SetValue("Island", "\"" + path + "\"");
            else
                key.DeleteValue("Island", throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
        }
    }

    /// <summary>Проверяет обновления. Возвращает строку для показа пользователю.</summary>
    public async Task<string> CheckUpdateAsync(bool announce)
    {
        if (string.IsNullOrWhiteSpace(Settings.Current.UpdateFeed))
            return "Источник обновлений не задан.";

        try
        {
            var info = await Updates.CheckAsync(Settings.Current.UpdateFeed, UpdateService.CurrentVersion);
            if (info is null)
                return $"Установлена последняя версия {UpdateService.CurrentVersion.ToString(3)}.";

            _pendingUpdate = await Updates.DownloadAsync(info);
            Notify(new ToastInfo($"Обновление {info.Version} готово — нажмите, чтобы перезапустить", Icons.Update, "info", 8, ApplyUpdate));
            return $"Версия {info.Version} скачана. Она установится при перезапуске.";
        }
        catch (Exception ex)
        {
            if (announce)
                Notify("Не удалось проверить обновления", Icons.Warning, "warn");
            return "Не удалось проверить обновления: " + ex.Message;
        }
    }

    public void ApplyUpdate()
    {
        if (_pendingUpdate is null || !UpdateService.Apply(_pendingUpdate))
            return;
        Application.Current.Shutdown();
    }

    private async Task CheckUpdateLaterAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(25));
        if (Settings.Current.AutoUpdate && !Demo)
            await CheckUpdateAsync(announce: false);
    }

    public void Dispose()
    {
        _poll.Stop();
        _slow.Stop();
        if (Recorder.IsRecording)
            Recorder.StopAsync().Wait(TimeSpan.FromSeconds(5));
        Media.Dispose();
        _stats.Dispose();
        Database.Dispose();
    }

    /// <summary>Кладёт текст в буфер так, чтобы он не попал в историю и не вызвал подсказку ИИ.</summary>
    public void MuteClipboardBriefly() => _selfCopyUntil = Environment.TickCount64 + 1500;

    /// <summary>
    /// Секундный опрос. Дорогие проверки идут реже: список сетевых интерфейсов для VPN читается
    /// около десяти миллисекунд, поэтому он опрашивается раз в пять секунд и в фоновом потоке —
    /// иначе раз в секунду анимация теряла бы кадр.
    /// </summary>
    private void Poll()
    {
        _pollCount++;
        Media.Poll();
        Reminders.Poll();
        Pomodoro.Poll(DateTime.Now);
        Recorder.Poll();
        if (_pollCount % 2 == 0)
        {
            Downloads.Poll();
            Privacy.Poll();
            SystemNotifications.Poll();
            if (Settings.Current.WatchSteam)
                Steam.Poll();
            Torrents.Poll();
            PollStats();
        }

        if (_pollCount % 30 == 3)
            AnnounceEvents();

        if (_pollCount % 5 == 2)
            UpdatePowerSaving();

        if (_pollCount % 3 == 0)
            WatchWindowsTheme();

        if (_pollCount % 5 == 1 && !_vpnBusy)
        {
            _vpnBusy = true;
            Task.Run(() =>
            {
                try
                {
                    Vpn.Poll();
                }
                finally
                {
                    _vpnBusy = false;
                }
            });
        }

        Ticked?.Invoke();
    }

    /// <summary>Статистику снимаем, только пока она на экране: в пилюле или на открытой странице.</summary>
    private void PollStats()
    {
        if (_statsBusy || (!Settings.Current.PillShowStats && StatsWatchers <= 0))
            return;

        _statsBusy = true;
        var gpu = StatsWatchers > 0;
        Task.Run(() =>
        {
            try
            {
                _stats.Poll(gpu);
            }
            finally
            {
                _statsBusy = false;
            }
        });
    }

    /// <summary>За десять минут до события календаря остров напоминает о нём — один раз.</summary>
    private void AnnounceEvents()
    {
        var now = DateTime.Now;
        if (Calendar.Next(now) is not { } next || next.Start <= now || next.Start - now > TimeSpan.FromMinutes(10))
            return;

        if (!_announcedEvents.Add(next.Title + next.Start.Ticks))
            return;

        var minutes = Math.Max(1, (int)Math.Round((next.Start - now).TotalMinutes));
        Chime("alert");
        Notify(new ToastInfo($"Через {minutes} мин: {next.Title}", Icons.Calendar, "warn", 8));
    }

    /// <summary>Звук события: alert — таймер и напоминание, success — готово, toast — уведомление.</summary>
    public void Chime(string kind)
    {
        if (App.Offscreen || Demo)
            return;

        var settings = Settings.Current;
        if (settings.UiSounds)
        {
            UiSounds.Play(kind, settings.SoundVolume);
            return;
        }

        // Звуки интерфейса выключены, но о таймере и конце помодоро всё равно нужно сказать.
        if (kind == "alert")
            System.Media.SystemSounds.Exclamation.Play();
        else if (kind == "success")
            System.Media.SystemSounds.Asterisk.Play();
    }

    /// <summary>Тема Windows сменилась, а остров настроен «как в Windows».</summary>
    public event Action? ThemeChanged;

    private bool? _windowsDark;

    private void WatchWindowsTheme()
    {
        if (Settings.Current.Theme != "system")
        {
            _windowsDark = null;
            return;
        }

        var dark = Platform.Personalization.ThemeSwitch.IsDark();
        if (_windowsDark is { } before && before != dark)
            ThemeChanged?.Invoke();
        _windowsDark = dark;
    }

    /// <summary>
    /// Энергосбережение: «auto» — пока ноутбук от батареи или в Windows включена экономия заряда,
    /// «on» — всегда, «off» — никогда.
    /// </summary>
    public void UpdatePowerSaving()
    {
        var mode = Settings.Current.PowerSaver;
        var (battery, saver) = SystemStatusReader.Power();
        var saving = mode == "on" || (mode == "auto" && (battery || saver));
        if (saving == PowerSaving)
            return;

        PowerSaving = saving;
        PowerSavingChanged?.Invoke();
        if (_pollCount > 3 && mode == "auto")
        {
            Notify(new ToastInfo(saving ? "Энергосбережение: анимации упрощены, пока ноутбук от батареи" : "Питание от сети — анимации снова полные",
                Icons.Leaf, "info", 3.2, Tag: "power", Ambient: true));
        }
    }

    private void SlowPoll()
    {
        _ = RefreshWeatherAsync();
        _ = Calendar.RefreshAsync(Settings.Current.CalendarFeeds);
        License.Refresh();
        if (Settings.Current.AutoUpdate && !UpdateReady && !Demo)
            _ = CheckUpdateAsync(announce: false);
    }

    private void OnSettingsChanged()
    {
        Clips.Limit = Settings.Current.ClipboardLimit;
        Media.OnlineCovers = Settings.Current.OnlineCovers;
        Torrents.Address = Settings.Current.TorrentAddress;
        Pomodoro.Rounds = Settings.Current.PomodoroRounds;
        UpdatePowerSaving();
        if (_calendarFeeds != Settings.Current.CalendarFeeds)
        {
            _calendarFeeds = Settings.Current.CalendarFeeds;
            _ = Calendar.RefreshAsync(_calendarFeeds);
        }

        License.Refresh();
    }

    private async Task LoadDemoCoverAsync()
    {
        if (DemoTrack is null)
            return;

        var cover = await new CoverFinder().FindAsync(DemoTrack, allowOnline: true);
        if (cover is null || DemoTrack is null)
            return;

        DemoTrack = DemoTrack with { Cover = cover };
        Media.RaiseChanged();
    }
}
