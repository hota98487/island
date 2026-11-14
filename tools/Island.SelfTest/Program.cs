using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Island.Core.Commands;
using Island.Core.Focus;
using Island.Core.Geometry;
using Island.Core.Licensing;
using Island.Core.Lyrics;
using Island.Core.Motion;
using Island.Core.State;
using Island.Core.Text;
using Island.Platform.Audio;
using Island.Platform.Capture;
using Island.Platform.Lyrics;
using Island.Platform.Media;
using Island.Platform.Network;
using Island.Platform.Shelf;
using Island.Platform.Shell;
using Island.Platform.Storage;
using Island.Platform.Weather;

namespace Island.SelfTest;

/// <summary>
/// Самопроверка без интерфейса острова. Запуск: dotnet run --project tools/Island.SelfTest [-- группа …].
/// Группы: core, store, net, system, capture, record. Без аргументов идут все.
/// Отдельная группа ui (только явно) проверяет запущенный остров мышью и клавиатурой.
/// Для OCR, QR и записи на экране на пару секунд появляется собственное тестовое окно —
/// чужое содержимое экрана не снимается.
/// </summary>
internal static class Program
{
    private static int _passed;
    private static int _failed;

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        // Как и само приложение, проверка работает в физических пикселях.
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        bool Wants(string group) => args.Length == 0 || args.Contains(group);

        if (Wants("core"))
            Core();
        if (Wants("store"))
            Store();
        if (Wants("net"))
            Run(Network);
        if (Wants("system"))
            Run(SystemServices);
        if (Wants("capture") || Wants("record"))
            Capture(Wants("capture"), Wants("record"));

        // Проверка мышью берёт на себя курсор, поэтому идёт только по явной просьбе.
        if (args.Contains("ui"))
        {
            Section("Интерфейс вживую");
            UiProbe.Run(Check, note => Console.WriteLine("  ·  " + note));
        }

        Console.WriteLine();
        Console.WriteLine($"Итого: {_passed} пройдено, {_failed} не пройдено.");
        return _failed == 0 ? 0 : 1;
    }

    // ── Ядро ─────────────────────────────────────────────────────────────────

    private static void Core()
    {
        Section("Ядро");
        var now = new DateTime(2026, 11, 12, 15, 0, 0);

        var timer = CommandParser.Parse("таймер 5 мин чай", now);
        Check("таймер 5 мин чай", timer.Kind == ParsedKind.Timer && timer.Delay == TimeSpan.FromMinutes(5) && timer.Text == "Чай");
        Check("таймер 1ч 30м", CommandParser.Parse("таймер 1ч 30м", now).Delay == TimeSpan.FromMinutes(90));
        Check("90 сек", CommandParser.Parse("90 сек", now) is { Kind: ParsedKind.Timer } short1 && short1.Delay == TimeSpan.FromSeconds(90));
        Check("timer 1:30", CommandParser.Parse("timer 1:30", now).Delay == TimeSpan.FromSeconds(90));

        var later = CommandParser.Parse("напомни в 18:30 позвонить маме", now);
        Check("напомни в 18:30", later.Kind == ParsedKind.Reminder && later.Due == new DateTime(2026, 11, 12, 18, 30, 0) && later.Text == "Позвонить маме");
        var past = CommandParser.Parse("напомни в 9 зарядка", now);
        Check("напомни в 9 → завтра", past.Kind == ParsedKind.Reminder && past.Due == new DateTime(2026, 11, 13, 9, 0, 0));
        Check("напомни завтра в 7:15", CommandParser.Parse("напомни завтра в 7:15 встать", now).Due == new DateTime(2026, 11, 13, 7, 15, 0));
        Check("напомни через 2 часа", CommandParser.Parse("напомни через 2 часа выключить духовку", now) is { Kind: ParsedKind.Timer } r && r.Delay == TimeSpan.FromHours(2));

        Check("2+2*2 = 6", Math.Abs(CommandParser.Parse("2+2*2").Number - 6) < 1e-9);
        Check("(12+3)*4 = 60", Math.Abs(CommandParser.Parse("(12+3)*4").Number - 60) < 1e-9);
        Check("200 + 15% = 230", Math.Abs(CommandParser.Parse("200 + 15%").Number - 230) < 1e-9);
        Check("200 * 15% = 30", Math.Abs(CommandParser.Parse("200 * 15%").Number - 30) < 1e-9);
        Check("sqrt(2)^2 = 2", Math.Abs(CommandParser.Parse("sqrt(2)^2").Number - 2) < 1e-9);
        Check("2^10 = 1024", Math.Abs(CommandParser.Parse("2^10").Number - 1024) < 1e-9);
        Check("1,5 x 4 = 6", Math.Abs(CommandParser.Parse("1,5 x 4").Number - 6) < 1e-9);
        Check("«chrome» — запрос", CommandParser.Parse("chrome").Kind == ParsedKind.Query);
        Check("«2024» — запрос, не пример", CommandParser.Parse("2024").Kind == ParsedKind.Query);
        Check("«excel» — запрос", CommandParser.Parse("excel").Kind == ParsedKind.Query);

        // Помодоро: работа → короткий перерыв → … → длинный перерыв после нужного числа раундов.
        var pomodoro = new Pomodoro { Rounds = 2 };
        var finished = new List<(PomodoroPhase, PomodoroPhase)>();
        pomodoro.PhaseFinished += (done, next) => finished.Add((done, next));
        pomodoro.Start(now);
        Check("Помодоро: старт — работа 25 мин", pomodoro.Phase == PomodoroPhase.Work && pomodoro.Remaining(now) == TimeSpan.FromMinutes(25) && pomodoro.Current?.Subtitle == "25:00");
        pomodoro.Pause(now.AddMinutes(10));
        Check("Помодоро: пауза держит остаток", pomodoro.IsPaused && pomodoro.Remaining(now.AddHours(3)) == TimeSpan.FromMinutes(15));
        pomodoro.Resume(now.AddMinutes(20));
        pomodoro.Poll(now.AddMinutes(35));
        Check("Помодоро: после работы — перерыв", pomodoro.Phase == PomodoroPhase.ShortBreak && pomodoro.Completed == 1 && finished.Count == 1);
        pomodoro.Poll(now.AddMinutes(40));
        pomodoro.Poll(now.AddMinutes(65));
        Check("Помодоро: после 2 раундов — длинный перерыв", pomodoro.Phase == PomodoroPhase.LongBreak && pomodoro.Completed == 2 && pomodoro.Round == 2);
        pomodoro.Skip(now.AddMinutes(66));
        Check("Помодоро: пропуск перерыва — снова работа, раунд 1", pomodoro.Phase == PomodoroPhase.Work && pomodoro.Round == 1);
        pomodoro.Stop(now.AddMinutes(67));
        Check("Помодоро: сброс", pomodoro.Phase == PomodoroPhase.Idle && pomodoro.Current is null);

        var expanded = SnippetStore.Expand("Сегодня {дата}, в {время}: {буфер}", "текст", new DateTime(2026, 11, 13, 9, 5, 0));
        Check("Шаблон: подстановки", expanded == "Сегодня 13 ноября 2026, в 09:05: текст");

        var sized = new IslandMotion();
        sized.SetPillScale(1.16);
        sized.Snap();
        Check("Размер пилюли: большая выше обычной", sized.PillHeight > IslandMotion.DefaultPillHeight && Math.Abs(sized.Height - sized.PillHeight) < 0.01);

        var lyrics = LrcParser.Parse("[offset:0]\n[00:12.50]Первая\n[00:15.00][01:00.00]Припев\n[00:20.10]Третья <00:21.00>слово");
        Check("LRC: 4 строки по времени", lyrics is { Synced: true, Lines.Count: 4 } && lyrics.Lines[1].Text == "Припев" && lyrics.Lines[3].Time == TimeSpan.FromMinutes(1));
        Check("LRC: строка по позиции", lyrics.IndexAt(TimeSpan.FromSeconds(16)) == 1 && lyrics.IndexAt(TimeSpan.FromSeconds(5)) == -1 && lyrics.IndexAt(TimeSpan.FromSeconds(999)) == 3);
        Check("LRC: метки слов убраны", lyrics.Lines[2].Text == "Третья слово");

        Check("Чистка: Official Video", TrackCleaner.Normalize("QueenVEVO", "Queen - Bohemian Rhapsody (Official Video Remastered)") == ("Queen", "Bohemian Rhapsody"));
        Check("Чистка: feat.", TrackCleaner.Normalize("Daft Punk", "Get Lucky feat. Pharrell Williams") == ("Daft Punk", "Get Lucky"));
        Check("Чистка: Topic", TrackCleaner.Normalize("Кино - Topic", "Группа крови").Artist == "Кино");

        var blocks = Markdown.Parse("# Заголовок\nТекст с **жирным** и `кодом`.\n\n- раз\n- два\n\n```cs\nvar x = 1;\n```\n| a | b |\n|---|---|\n| 1 | 2 |");
        Check("Markdown: блоки", blocks.Select(block => block.Kind).SequenceEqual([MdBlockKind.Heading, MdBlockKind.Paragraph, MdBlockKind.ListItem, MdBlockKind.ListItem, MdBlockKind.Code, MdBlockKind.Table]));
        Check("Markdown: начертания", blocks[1].Inlines.Any(inline => inline is { Bold: true, Text: "жирным" }) && blocks[1].Inlines.Any(inline => inline is { Code: true, Text: "кодом" }));
        Check("Markdown: «2 * 3» не курсив", Markdown.ParseInline("2 * 3 * 4").All(inline => !inline.Italic));
        Check("Markdown: ссылка", Markdown.ParseInline("см. [сайт](https://example.com) и https://a.b/c.").Count(inline => inline.Link is not null) == 2);
        Check("Чистый текст", PlainText.Clean("  Привет мир​  \r\n\r\n\r\n\r\nстрока\t") == "  Привет мир" + Environment.NewLine + Environment.NewLine + "строка");

        var points = new Vec2[IslandOutline.PointCount];
        var wave = new double[LiquidEdge.Nodes];
        var edge = new LiquidEdge { AmbientTarget = 1 };
        edge.Kick(0.5, 300);
        var motion = new IslandMotion();
        motion.SetMode(IslandMode.Expanded);
        var finite = true;
        var maxWidth = 0d;
        for (var i = 0; i < 240; i++)
        {
            motion.Step(1 / 120.0);
            edge.Inertia(motion.BottomAcceleration, 1 / 120.0);
            edge.Step(1 / 120.0);
            edge.Fill(wave);
            IslandOutline.Build(points, motion.Width, motion.Height, motion.Radius, motion.OpenAmount, wave, 0, 0, 0);
            maxWidth = Math.Max(maxWidth, motion.Width);
            foreach (var point in points)
                finite &= double.IsFinite(point.X) && double.IsFinite(point.Y);
        }

        Check("Силуэт: все точки конечны", finite);
        Check($"Раскрытие: сходится к {IslandMotion.PanelWidth}, перелёт {maxWidth - IslandMotion.PanelWidth:0.0} пикс", motion.IsSettled && Math.Abs(motion.Width - IslandMotion.PanelWidth) < 0.5 && maxWidth - IslandMotion.PanelWidth is > 0.5 and < 40);
        Check("Попадание в силуэт", IslandOutline.Contains(0, 0, 200, 40, 20) && !IslandOutline.Contains(99, 19, 200, 40, 20) && IslandOutline.Contains(99, 19, 200, 40, 20, margin: 8));

        var state = new IslandStateController();
        state.Update(true, false, 0);
        var early = state.Mode;
        state.Update(true, false, 0.1);
        var opened = state.Mode;
        state.Update(false, false, 0.2);
        state.Update(false, false, 0.3);
        var held = state.Mode;
        state.Update(false, false, 0.6);
        Check("Состояние: паузы раскрытия и закрытия", early == IslandMode.Collapsed && opened == IslandMode.Expanded && held == IslandMode.Expanded && state.Mode == IslandMode.Collapsed);

        var (secret, open) = LicenseKey.CreateKeyPair();
        var key = LicenseKey.Issue(secret, "Тест", DateTime.UtcNow.Date.AddDays(10));
        Check("Ключ: подпись сходится", LicenseKey.TryRead(key, open, out var payload) && payload.Owner == "Тест");
        Check("Ключ: чужой ключ отвергнут", !LicenseKey.TryRead(key, out _) && !LicenseKey.TryRead(key[..^3] + "abc", open, out _));
        var first = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        Check("Пробный срок: 5-й день", LicenseStatus.Evaluate(first, first.AddDays(4.5), first.AddDays(4.5), null) is { Kind: LicenseKind.Trial, TrialDaysLeft: 10 });
        Check("Пробный срок: вышел", LicenseStatus.Evaluate(first, first.AddDays(15), first.AddDays(15), null).Kind == LicenseKind.Free);
        Check("Пробный срок: часы назад не помогают", LicenseStatus.Evaluate(first, first.AddDays(20), first.AddDays(2), null).Kind == LicenseKind.Free);
    }

    // ── Хранилище ────────────────────────────────────────────────────────────

    private static void Store()
    {
        Section("Хранилище");
        var folder = Path.Combine(Path.GetTempPath(), "island-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            using var database = new IslandDatabase(Path.Combine(folder, "test.db"));
            var clips = new ClipboardStore(database) { Limit = 3 };
            clips.AddText("один");
            clips.AddText("два");
            clips.AddText("один");
            Check("Буфер: повтор поднимает запись", clips.Count() == 2 && clips.Search(null)[0].Text == "один");
            clips.SetPinned(clips.Search("два")[0].Id, true);
            clips.AddText("три");
            clips.AddText("четыре");
            clips.AddText("пять");
            Check("Буфер: лимит не трогает закреплённое", clips.Search(null, "pinned").Count == 1 && clips.Search(null).Count == 4);
            clips.AddImage([1, 2, 3, 4]);
            Check("Буфер: картинка и фильтры", clips.Search(null, "image").Count == 1 && clips.Search("100%").Count == 0);
            clips.Clear();
            Check("Буфер: очистка оставляет закреплённое", clips.Count() == 1);

            var snippets = new SnippetStore(database);
            var first = snippets.Save(null, "", "user@example.com");
            var second = snippets.Save(null, "Адрес", "Москва, ул. Пример, 1");
            snippets.MarkUsed(second);
            Check("Шаблоны: сохранение и порядок по использованию", snippets.List().Count == 2 && snippets.List()[0].Id == second && snippets.List()[1].Title == "user@example.com");
            Check("Шаблоны: поиск", snippets.List("москва").Count == 1);
            snippets.Delete(first);
            Check("Шаблоны: удаление", snippets.List().Count == 1);

            var shelf = new ShelfStore(database);
            var sample = Path.Combine(folder, "файл.txt");
            File.WriteAllText(sample, "x");
            shelf.AddPath(sample);
            shelf.AddPath(sample);
            shelf.AddText("Заметка с полки");
            shelf.AddLink("https://example.com/page");
            Check("Полка: ссылка, текст, файл без дублей", shelf.List().Count == 3 && shelf.List().Count(item => item.Owned) == 2);
            shelf.Clear();
            Check("Полка: чужой файл не удаляется", shelf.List().Count == 0 && File.Exists(sample));

            var reminders = new ReminderStore(database);
            ReminderEntry? fired = null;
            reminders.Due += entry => fired = entry;
            reminders.AddAt(DateTime.Now.AddMilliseconds(-10), "Сработать");
            reminders.Add(TimeSpan.FromMinutes(3), "Чай");
            Check("Напоминания: срабатывание и отсчёт", fired?.Text == "Сработать" && reminders.Current is { Title: "Чай" } && reminders.Upcoming().Count == 1);

            var values = new KeyValueStore(database);
            values.Set("k", "1");
            values.Set("k", "2");
            Check("Ключ-значение", values.Get("k") == "2" && values.Get("нет") is null);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(folder, true);
            }
            catch (IOException)
            {
            }
        }
    }

    // ── Сеть ─────────────────────────────────────────────────────────────────

    private static async Task Network()
    {
        Section("Сеть");
        var folder = Path.Combine(Path.GetTempPath(), "island-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        using (var database = new IslandDatabase(Path.Combine(folder, "net.db")))
        {
            var lyrics = new LyricsService(database);
            var watch = Stopwatch.StartNew();
            var document = await lyrics.GetAsync("Queen", "Bohemian Rhapsody (Remastered 2011)", "", TimeSpan.FromSeconds(355));
            Check($"LRCLIB: синхронный текст, {document.Lines.Count} строк, {watch.ElapsedMilliseconds} мс", document is { Synced: true, Lines.Count: > 20 });
            watch.Restart();
            var cached = await lyrics.GetAsync("Queen", "Bohemian Rhapsody", "", TimeSpan.FromSeconds(355));
            Check($"LRCLIB: повтор из кэша, {watch.ElapsedMilliseconds} мс", cached.Lines.Count == document.Lines.Count && watch.ElapsedMilliseconds < 200);
            var russian = await lyrics.GetAsync("Кино", "Группа крови", "", TimeSpan.Zero);
            Check($"LRCLIB: русский трек, {russian.Lines.Count} строк", russian.Lines.Count > 5);
            var missing = await lyrics.GetAsync("zzqq no such artist", "qqzz no such song 12345", "", TimeSpan.Zero);
            Check("LRCLIB: несуществующий трек — пусто", missing.IsEmpty);
        }

        var weather = await new WeatherClient().LoadAsync("Москва");
        Check($"Погода: {weather?.Place} {weather?.Summary}, часов {weather?.Hours.Count}, дней {weather?.Days.Count}", weather is { Hours.Count: 12, Days.Count: >= 5 });
        Check("Погода: несуществующий город", await new WeatherClient().LoadAsync("Ыыыыжжжж") is null);

        var covers = new CoverFinder();
        var cover = await covers.FindAsync(new Island.Core.Media.MediaSnapshot { SourceId = "test", Title = "Bohemian Rhapsody", Artist = "Queen" }, allowOnline: true);
        Check($"Обложка из каталога: {cover?.Length ?? 0} байт", cover is { Length: > 5000 });

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(folder, true);
        }
        catch (IOException)
        {
        }
    }

    // ── Система ──────────────────────────────────────────────────────────────

    private static async Task SystemServices()
    {
        Section("Система");
        var smtc = new SmtcSource();
        await smtc.StartAsync();
        await Task.Delay(1200);
        Console.WriteLine($"  ·  Системный медиасеанс: {(smtc.Current is null ? "нет" : $"есть, играет: {smtc.Current.IsPlaying}, обложка: {smtc.Current.Cover is not null}, длительность: {smtc.Current.Duration.TotalSeconds:0} с")}");

        var apps = await Task.Run(AppVolumes.List);
        if (AppVolumes.LastError is { } audioError)
            Console.WriteLine("  ·  Ошибка микшера: " + audioError);
        Console.WriteLine($"  ·  Звук программ: {(apps.Count == 0 ? "сессий нет" : string.Join(", ", apps.Select(app => $"{app.Name} {app.Volume:0%}{(app.Playing ? " ▶" : "")}")))}");
        Check("Микшер: список звуковых сессий читается", apps.All(app => app.Volume is >= 0 and <= 1 && app.Name.Length > 0));

        var recent = await RecentFiles.LoadAsync(20);
        Console.WriteLine($"  ·  Недавние файлы: {recent.Count}, из них загрузок: {recent.Count(file => file.FromDownloads)}");
        Check("Недавние файлы: только существующие файлы", recent.All(file => File.Exists(file.Path)));

        var privacy = new Island.Platform.Privacy.PrivacyWatch();
        privacy.Poll();
        Console.WriteLine($"  ·  Микрофон: {(privacy.MicrophoneInUse ? string.Join(", ", privacy.MicrophoneApps.DefaultIfEmpty("занят")) : "свободен")}, камера: {(privacy.CameraInUse ? string.Join(", ", privacy.CameraApps.DefaultIfEmpty("занята")) : "свободна")}");

        var aimp = new AimpSource();
        aimp.Poll();
        var winamp = new WinampSource();
        winamp.Poll();
        Console.WriteLine($"  ·  AIMP: {(aimp.Current is null ? "не запущен" : "найден")}, Winamp: {(winamp.Current is null ? "не запущен" : "найден")}");

        var catalog = new AppCatalog();
        var watch = Stopwatch.StartNew();
        await catalog.LoadAsync();
        var calculator = catalog.Search("калькулятор").Concat(catalog.Search("calculator")).FirstOrDefault();
        Check($"Каталог приложений загружен за {watch.ElapsedMilliseconds} мс, калькулятор: «{calculator?.Name}»", calculator is not null);
        Check("Каталог: неверная раскладка («rfkmrekznjh»)", catalog.Search("rfkmrekznjh").Count > 0 || catalog.Search("сфдсгдфещк").Count > 0);
        if (calculator is not null)
        {
            var icon = ShellThumbnail.Get(calculator.ParsingName, 64, iconOnly: true);
            Check($"Значок приложения {icon?.Width}×{icon?.Height}", icon is { Width: >= 32 } && icon.Pixels.Any(value => value != 0));
        }

        var explorer = ShellThumbnail.Get(Environment.GetFolderPath(Environment.SpecialFolder.Windows), 48, iconOnly: true);
        Check("Значок папки", explorer is { Width: > 0 });

        var volume = new EndpointVolume();
        Check($"Громкость: {volume.GetScalar():0%}, уровень сигнала {volume.Peak():0.00}", volume.Available);

        var wifi = WifiRadio.Status();
        Console.WriteLine($"  ·  Wi-Fi: адаптер {(wifi.HasAdapter ? "есть" : "нет")}, включён: {wifi.IsOn}, сеть: {(wifi.Network is null ? "—" : "подключена")}, сигнал {wifi.Signal}%");
        var bluetooth = await BluetoothCenter.IsOnAsync();
        var devices = await BluetoothCenter.DevicesAsync();
        Console.WriteLine($"  ·  Bluetooth: {(bluetooth is null ? "нет модуля" : bluetooth.Value ? "включён" : "выключен")}, устройств: {devices.Count}, подключено: {devices.Count(device => device.Connected)}");
        Console.WriteLine($"  ·  VPN-профилей: {VpnWatch.Profiles().Count}");

        // Загрузке нужны два замера с паузой: первый только задаёт точку отсчёта.
        using (var stats = new Island.Platform.Status.SystemStats())
        {
            stats.Poll(withGpu: true);
            await Task.Delay(1100);
            var snapshot = stats.Poll(withGpu: true);
            Check($"Статистика: ЦП {snapshot.Cpu}%, ОЗУ {snapshot.RamUsedGb:0.0} из {snapshot.RamTotalGb:0.0} ГБ, ГП {(snapshot.Gpu is { } load ? load + "%" : "—")}", snapshot is { Detailed: true, RamTotalGb: > 0.5, Cpu: >= 0 and <= 100 });
            Console.WriteLine($"  ·  Температура: видеокарта {(snapshot.GpuTemperature is { } gpuHeat ? gpuHeat + "°" : "не сообщается")}, термозона {(snapshot.ZoneTemperature is { } zoneHeat ? zoneHeat + "°" : "не сообщается")}");
            Check("Температура в разумных пределах", snapshot.GpuTemperature is null or (>= 5 and <= 130) && snapshot.ZoneTemperature is null or (>= 15 and <= 125));
        }

        var calendar = new Island.Platform.Calendar.CalendarService();
        await calendar.RefreshAsync("");
        Console.WriteLine($"  ·  Календарь Windows: {(calendar.WindowsUnavailable ? "недоступен этой программе" : $"доступен, событий: {calendar.Events.Count}")}");
        Console.WriteLine($"  ·  Языки распознавания: {string.Join(", ", OcrReader.Languages())}");
        Console.WriteLine($"  ·  Мониторы: {string.Join("; ", ScreenCapture.Monitors().Select(m => $"{m.Width}×{m.Height} @{m.Dpi}"))}");
        Console.WriteLine($"  ·  Полноэкранное приложение на переднем плане: {FullscreenDetector.IsFullscreen(IntPtr.Zero, IntPtr.Zero)}");
    }

    // ── Захват ───────────────────────────────────────────────────────────────

    private static void Capture(bool stills, bool record)
    {
        Section("Захват экрана");
        const string secret = "https://example.com/island-selftest?v=42";
        using var form = new TestCard(secret);
        form.Show();
        form.Refresh();
        Application.DoEvents();
        Thread.Sleep(350);
        Application.DoEvents();

        var bounds = form.RectangleToScreen(form.ClientRectangle);
        if (stills)
        {
            var image = ScreenCapture.Capture(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
            var (r, g, b) = image.ColorAt(8, 8);
            Check($"Снимок области {image.Width}×{image.Height}, фон #{r:X2}{g:X2}{b:X2}", r == 255 && g == 255 && b == 255);
            var (mr, mg, mb) = image.ColorAt(image.Width - 30, image.Height - 30);
            Check($"Пипетка: цветная метка #{mr:X2}{mg:X2}{mb:X2}", mr == 0x0A && mg == 0x84 && mb == 0xFF);
            Check("PNG кодируется", ScreenCapture.EncodePng(image) is { Length: > 1000 } png && png[1] == 'P');

            var codes = QrTools.Decode(image);
            Check($"QR с экрана: {(codes.Count > 0 ? codes[0] : "не найден")}", codes.Contains(secret));

            Run(async () =>
            {
                var text = await OcrReader.ReadAsync(image);
                var flat = text.ReplaceLineEndings(" ");
                Check($"OCR: «{(flat.Length > 70 ? flat[..70] + "…" : flat)}»", flat.Contains("Island", StringComparison.OrdinalIgnoreCase) && flat.Contains("12345"));
                Check("OCR: кириллица", flat.Contains("Привет", StringComparison.OrdinalIgnoreCase));
            });
        }

        if (record)
        {
            var output = Path.Combine(Path.GetTempPath(), $"island-selftest-{Guid.NewGuid():N}.mp4");
            Run(async () =>
            {
                var recorder = new ScreenRecorder();
                var started = await recorder.StartAsync(new RecordOptions(bounds.Left, bounds.Top, bounds.Width, bounds.Height, 30, SystemAudio: true, Microphone: false, output));
                Check("Запись началась" + (recorder.LastError is null ? "" : ": " + recorder.LastError), started);
                if (!started)
                    return;

                // Очень тихий тон на секунду: проверяем, что звук системы действительно попадает в файл.
                await Task.Delay(900);
                using (var device = new NAudio.CoreAudioApi.MMDeviceEnumerator().GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia))
                using (var player = new NAudio.Wave.WasapiOut(device, NAudio.CoreAudioApi.AudioClientShareMode.Shared, false, 100))
                {
                    var tone = new NAudio.Wave.SampleProviders.SignalGenerator(48000, 2) { Frequency = 440, Gain = 0.004 };
                    player.Init(new NAudio.Wave.SampleProviders.SampleToWaveProvider(new NAudio.Wave.SampleProviders.OffsetSampleProvider(tone) { Take = TimeSpan.FromSeconds(1) }));
                    player.Play();
                    await Task.Delay(1300);
                }

                await Task.Delay(1000);
                var path = await recorder.StopAsync();
                var size = path is null ? 0 : new FileInfo(path).Length;
                Check($"Запись сохранена: {size / 1024} КБ" + (recorder.LastError is null ? "" : ", ошибка: " + recorder.LastError), size > 20_000);
                Console.WriteLine("  ·  Файл записи: " + output);
            });
        }

        form.Close();
    }

    // ── Служебное ────────────────────────────────────────────────────────────

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);

    private static void Run(Func<Task> body)
    {
        try
        {
            Task.Run(body).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Check("Исключение: " + ex.GetType().Name + ": " + ex.Message, false);
        }
    }

    private static void Section(string name)
    {
        Console.WriteLine();
        Console.WriteLine("== " + name);
    }

    private static void Check(string name, bool ok)
    {
        if (ok)
            _passed++;
        else
            _failed++;
        Console.WriteLine($"  {(ok ? "✓" : "✗")}  {name}");
    }

    /// <summary>Тестовая карточка: белый фон, строки текста, QR-код и цветная метка в углу.</summary>
    private sealed class TestCard : Form
    {
        private readonly bool[,]? _code;

        public TestCard(string qrText)
        {
            _code = QrTools.Encode(qrText);
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(60, 120);
            ClientSize = new Size(720, 400);
            BackColor = Color.White;
            TopMost = true;
            ShowInTaskbar = false;
            DoubleBuffered = true;
        }

        protected override bool ShowWithoutActivation => true;

        protected override void OnPaint(PaintEventArgs e)
        {
            var graphics = e.Graphics;
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using var big = new Font("Segoe UI", 20, FontStyle.Regular, GraphicsUnit.Pixel);
            using var small = new Font("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Pixel);
            graphics.DrawString("Island OCR test 12345", big, Brushes.Black, 24, 24);
            graphics.DrawString("Привет, это проверка распознавания", big, Brushes.Black, 24, 62);
            graphics.DrawString("Мелкий текст интерфейса: Файл  Правка  Вид  Справка", small, Brushes.Black, 24, 104);

            if (_code is not null)
            {
                const int module = 6;
                var size = _code.GetLength(0);
                for (var y = 0; y < size; y++)
                {
                    for (var x = 0; x < size; x++)
                    {
                        if (_code[y, x])
                            graphics.FillRectangle(Brushes.Black, 24 + x * module, 150 + y * module, module, module);
                    }
                }
            }

            using var accent = new SolidBrush(Color.FromArgb(0x0A, 0x84, 0xFF));
            graphics.FillRectangle(accent, ClientSize.Width - 60, ClientSize.Height - 60, 60, 60);
        }
    }
}
