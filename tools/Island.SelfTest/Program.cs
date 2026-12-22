using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Island.Core.Commands;
using Island.Core.Focus;
using Island.Core.Geometry;
using Island.Core.Lyrics;
using Island.Core.Motion;
using Island.Core.State;
using Island.Core.Text;
using Island.Core.Updates;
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

        // Пересчёт величин: единицы по-русски и по-английски, род единицы выбирается по паре.
        bool Converts(string text, double expected, string label) =>
            CommandParser.Parse(text, now) is { Kind: ParsedKind.Convert, Conversion: { IsCurrency: false } request } parsed
            && Math.Abs(parsed.Number - expected) <= Math.Abs(expected) * 1e-6 + 1e-9 && request.To.Label == label;
        Check("5 км в мили", Converts("5 км в мили", 3.106855961, "mi"));
        Check("10 miles to km", Converts("10 miles to km", 16.09344, "км"));
        Check("72 f в c", Converts("72 f в c", 22.2222222, "°C"));
        Check("-40 c в f = -40", Converts("-40 c в f", -40, "°F"));
        Check("0 c в k", Converts("0 c в k", 273.15, "K"));
        Check("2 гб в мб = 2048", Converts("2 гб в мб", 2048, "МБ"));
        Check("1,5 кг в фунты", Converts("1,5 кг в фунты", 3.306933933, "lb"));
        Check("100 км/ч в м/с", Converts("100 км/ч в м/с", 27.7777778, "м/с"));
        Check("«5 м в см» — метры, «5 м в сек» — минуты", Converts("5 м в см", 500, "см") && Converts("5 м в сек", 300, "с"));
        Check("1 000 м в км — пробел в числе", Converts("1 000 м в км", 1, "км"));
        Check("6 соток в м2", Converts("6 соток в м2", 600, "м²"));
        Check("2 ч в мин — пересчёт, не таймер", Converts("2 ч в мин", 120, "мин"));
        Check("«5 мин» остаётся таймером", CommandParser.Parse("5 мин", now).Kind == ParsedKind.Timer);
        Check("Разные роды не пересчитываются", CommandParser.Parse("5 км в кг", now).Kind == ParsedKind.Query && CommandParser.Parse("3 дня в париже", now).Kind == ParsedKind.Query);

        bool Money(string text, double amount, string from, string to) =>
            CommandParser.Parse(text, now) is { Kind: ParsedKind.Convert, Conversion: { IsCurrency: true } request }
            && Math.Abs(request.Amount - amount) < 1e-9 && request.From.Label == from && request.To.Label == to;
        Check("100 usd в rub", Money("100 usd в rub", 100, "USD", "RUB"));
        Check("50 евро в доллары", Money("50 евро в доллары", 50, "EUR", "USD"));
        Check("$20 в тенге", Money("$20 в тенге", 20, "USD", "KZT"));
        Check("1 500 рублей в юани", Money("1 500 рублей в юани", 1500, "RUB", "CNY"));
        Check("100 usd — в основную валюту", Money("100 usd", 100, "USD", "RUB") && Money("100 руб", 100, "RUB", "USD"));
        Check("Код валюты вне словаря: 10 usd в dkk", Money("10 usd в dkk", 10, "USD", "DKK"));
        Check("«5 фунтов»: в кг — масса, в рубли — валюта", Converts("5 фунтов в кг", 2.26796185, "кг") && Money("5 фунтов в рубли", 5, "GBP", "RUB"));

        var password = CommandParser.Parse("пароль 24", now);
        Check("пароль 24", password is { Kind: ParsedKind.Generate, Text: "password", Number: 24 });
        Check("пароль — 16 знаков, uuid", CommandParser.Parse("password", now).Number == CommandParser.DefaultPasswordLength && CommandParser.Parse("uuid", now) is { Kind: ParsedKind.Generate, Text: "uuid" });
        Check("«пароль от wifi» — запрос", CommandParser.Parse("пароль от wifi", now).Kind == ParsedKind.Query);
        var generated = Enumerable.Range(0, 200).Select(_ => Generators.Password(12)).ToList();
        Check("Пароль: длина, все виды знаков, без повторов",
            generated.All(item => item.Length == 12 && item.Any(char.IsLower) && item.Any(char.IsUpper) && item.Any(char.IsDigit) && item.Any(sign => !char.IsLetterOrDigit(sign)))
            && generated.Distinct().Count() == generated.Count && Generators.Password(1).Length == Generators.MinPassword && Generators.Password(999).Length == Generators.MaxPassword);
        Check("UUID", Guid.TryParse(Generators.Uuid(), out _) && Generators.Uuid() != Generators.Uuid());

        Check("не спать", CommandParser.Parse("не спать", now) is { Kind: ParsedKind.Awake } forever && forever.Delay == TimeSpan.Zero);
        Check("не спать 2 часа", CommandParser.Parse("не спать 2 часа", now) is { Kind: ParsedKind.Awake } awhile && awhile.Delay == TimeSpan.FromHours(2));
        Check("awake 45 мин", CommandParser.Parse("awake 45 мин", now).Delay == TimeSpan.FromMinutes(45));
        Check("«не спать на работе» — запрос", CommandParser.Parse("не спать на работе", now).Kind == ParsedKind.Query);

        // Мгновенные ответы. «Сейчас» — четверг, 12 ноября 2026 года.
        QuickAnswer? Answer(string text) => QuickAnswers.Find(text, now).FirstOrDefault();
        Check("дней до 31.12 = 49", Answer("дней до 31.12") is { Copy: "49", Icon: "calendar" });
        Check("сколько дней до нового года = 50", Answer("Сколько дней до Нового года?") is { Copy: "50" });
        Check("до 1.03 — уже следующий год, 109 дней", Answer("до 1.03") is { Copy: "109" });
        Check("до 31 декабря 2027", Answer("дней до 31 декабря 2027") is { Copy: "414" });
        Check("через 45 дней — 27.12.2026", Answer("через 45 дней") is { Copy: "27.12.2026" });
        Check("через 2 недели, 10 дней назад", Answer("через 2 недели") is { Copy: "26.11.2026" } && Answer("10 дней назад") is { Copy: "02.11.2026" });
        Check("неделя = 46", Answer("неделя") is { Copy: "46" });
        Check("какой день 9 мая — суббота", Answer("какой день 9 мая") is { Copy: "09.05.2026" } may && may.Title.Contains("суббота"));
        Check("день недели 01.01.2027 — пятница", Answer("день недели 01.01.2027")?.Title.Contains("пятница") == true);
        Check("Дата: 31.02 и 29.02 в невисокосный год не принимаются",
            !QuickAnswers.TryDate("31.02", now.Date, true, out _) && !QuickAnswers.TryDate("29.02.2027", now.Date, true, out _) && QuickAnswers.TryDate("29.02.2028", now.Date, true, out _));

        string There(string zone) => TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local, TimeZoneInfo.FindSystemTimeZoneById(zone)).ToString("HH:mm");
        Check("время в токио", Answer("время в токио") is { Icon: "clock" } tokyo && tokyo.Copy == There("Tokyo Standard Time") && tokyo.Title == "Токио — " + tokyo.Copy);
        Check("сколько времени в нью-йорке, time in london",
            Answer("сколько времени в нью-йорке")?.Copy == There("Eastern Standard Time") && Answer("time in london")?.Copy == There("GMT Standard Time"));

        var orange = QuickAnswers.Find("#FF8800", now);
        Check("#ff8800 → HEX, RGB, HSL", orange.Select(item => item.Copy).SequenceEqual(["#FF8800", "rgb(255, 136, 0)", "hsl(32, 100%, 50%)"]) && orange.All(item => item.Color == "#FF8800"));
        Check("#f80, rgb(…), hsl(…)", Answer("#f80")?.Copy == "#FF8800" && Answer("rgb(255,136,0)")?.Copy == "#FF8800" && Answer("hsl(0, 100%, 50%)")?.Copy == "#FF0000" && Answer("hsl(240 100 50)")?.Copy == "#0000FF");
        Check("rgb(300,0,0) — не цвет", Answer("rgb(300,0,0)") is null && Answer("#ggg") is null);

        Check("255 в hex = 0xFF", Answer("255 в hex") is { Title: "255 = 0xFF", Copy: "FF", Icon: "number" });
        Check("0xff = 255, 0b1010 = 10", Answer("0xff") is { Copy: "255" } && Answer("0b1010") is { Copy: "10" });
        Check("10 в двоичную, 8 to oct", Answer("10 в двоичную") is { Title: "10 = 0b1010" } && Answer("8 to oct") is { Copy: "10" });

        var rolls = Enumerable.Range(0, 60).Select(_ => int.Parse(Answer("кубик")!.Copy)).ToList();
        Check("кубик — от 1 до 6, d20 — до 20", rolls.All(roll => roll is >= 1 and <= 6) && rolls.Distinct().Count() > 2 && int.Parse(Answer("d20")!.Copy) is >= 1 and <= 20);
        Check("монетка, случайное 5-5, random 10", Answer("монетка")?.Copy is "Орёл" or "Решка" && Answer("случайное 5-5")?.Copy == "5" && int.Parse(Answer("random 10")!.Copy) is >= 1 and <= 10);
        Check("Обычные запросы ответов не дают", new[] { "chrome", "до свидания", "время", "день рождения", "5 дней", "2024", "excel 2019" }.All(text => QuickAnswers.Find(text, now).Count == 0));
        Check("Склонение: 1 день, 3 дня, 11 дней, 21 день", QuickAnswers.Plural(1, "день", "дня", "дней") == "1 день" && QuickAnswers.Plural(3, "день", "дня", "дней") == "3 дня"
            && QuickAnswers.Plural(11, "день", "дня", "дней") == "11 дней" && QuickAnswers.Plural(21, "день", "дня", "дней") == "21 день");

        // Текстовые инструменты.
        Check("Текст: регистр и заголовки", TextTools.Apply("upper", "привет") == "ПРИВЕТ" && TextTools.Apply("lower", "МИР") == "мир" && TextTools.Apply("title", "привет, мир") == "Привет, Мир");
        Check("Текст: Base64 туда и обратно", TextTools.Apply("base64", "привет") == "0L/RgNC40LLQtdGC" && TextTools.Apply("unbase64", "0L/RgNC40LLQtdGC") == "привет" && TextTools.Apply("unbase64", "!!!") is null);
        Check("Текст: MD5 и SHA-256", TextTools.Apply("md5", "hello") == "5d41402abc4b2a76b9719d911017c592"
            && TextTools.Apply("sha256", "hello") == "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824");
        Check("Текст: URL", TextTools.Apply("urlencode", "a b&c") == "a%20b%26c" && TextTools.Apply("urldecode", "a%20b%26c+d") == "a b&c d");
        Check("Текст: транслит", TextTools.Translit("Привет, Щука ЩУКА") == "Privet, Shchuka SHCHUKA");
        var pretty = TextTools.Apply("json", "{\"a\":1,\"б\":[1,2]}");
        Check("Текст: JSON", pretty is not null && pretty.Contains('\n') && pretty.Contains('б') && TextTools.Apply("minjson", pretty) == "{\"a\":1,\"б\":[1,2]}" && TextTools.Apply("json", "не json") is null);
        Check("Текст: строки, счёт, переворот", TextTools.Apply("sort", "б\nа\nв") == string.Join(Environment.NewLine, "а", "б", "в") && TextTools.Apply("unique", "а\nа\nб") == "а" + Environment.NewLine + "б"
            && TextTools.Apply("count", "два слова")!.Contains("слов: 2") && TextTools.Apply("reverse", "абв") == "вба");
        Check("Текст: поиск инструмента", TextTools.Match("sha256 hello") is [{ Tool.Id: "sha256", Argument: "hello" }] && TextTools.Match("base64 decode aGk=") is [{ Tool.Id: "unbase64", Argument: "aGk=" }]
            && TextTools.Match("upp") is [{ Tool.Id: "upper", Argument: null }] && TextTools.Match("base64")[0].Tool.Id == "base64" && TextTools.Match("ab").Count == 0 && TextTools.Match("chrome").Count == 0);

        Check("Раскладка: ghbdtn → привет, руддщ → hello", LayoutSwitch.Swap("ghbdtn") == "привет" && LayoutSwitch.Swap("руддщ") == "hello");
        Check("Раскладка: знаки, регистр и обратный путь", LayoutSwitch.Swap("Ghbdtn? vbh!") == "Привет, мир!" && LayoutSwitch.Swap(LayoutSwitch.Swap("Привет, мир")) == "Привет, мир");

        Check("Сайты: yt, вики, адрес", WebShortcuts.Find("yt lofi beats")?.Url == "https://www.youtube.com/results?search_query=lofi%20beats"
            && WebShortcuts.Find("вики остров")?.Url.Contains("wikipedia.org") == true && WebShortcuts.Find("github.com/dotnet")?.Url == "https://github.com/dotnet");
        Check("Сайты: файлы, числа и обычные слова — не адреса", new[] { "readme.md", "отчёт.pdf", "1.5", "chrome", "привет мир", "g" }.All(text => WebShortcuts.Find(text) is null));

        // Секундомер.
        var lapTimer = new LapTimer();
        lapTimer.Start(now);
        lapTimer.Poll(now.AddSeconds(65));
        Check("Секундомер: идёт, в пилюле 1:05", lapTimer is { IsRunning: true, Current: { Kind: Island.Core.Activities.ActivityKind.Stopwatch, Subtitle: "1:05" } } && lapTimer.Elapsed(now.AddSeconds(65)) == TimeSpan.FromSeconds(65));
        Check("Секундомер: круги", lapTimer.Lap(now.AddSeconds(70)) == TimeSpan.FromSeconds(70) && lapTimer.Lap(now.AddSeconds(100)) == TimeSpan.FromSeconds(30) && lapTimer.Laps.Count == 2);
        lapTimer.Pause(now.AddSeconds(120));
        Check("Секундомер: пауза держит время", !lapTimer.IsRunning && lapTimer.IsActive && lapTimer.Elapsed(now.AddHours(5)) == TimeSpan.FromSeconds(120) && lapTimer.Current?.Subtitle == "пауза · 2:00" && lapTimer.Lap(now.AddHours(5)) is null);
        lapTimer.Toggle(now.AddSeconds(600));
        Check("Секундомер: продолжение", lapTimer.Elapsed(now.AddSeconds(610)) == TimeSpan.FromSeconds(130));
        lapTimer.Reset();
        Check("Секундомер: сброс и формат", !lapTimer.IsActive && lapTimer.Current is null && lapTimer.Laps.Count == 0 && LapTimer.Format(TimeSpan.FromSeconds(3723)) == "1:02:03" && LapTimer.Format(TimeSpan.FromSeconds(7.9)) == "0:07");

        var eyes = new BreakReminder { Interval = TimeSpan.FromMinutes(20) };
        var none = TimeSpan.Zero;
        Check("Перерыв для глаз: через 20 минут работы, простой обнуляет отсчёт",
            !eyes.Poll(now, none) && !eyes.Poll(now.AddMinutes(19), none) && eyes.Poll(now.AddMinutes(20), none) && !eyes.Poll(now.AddMinutes(21), none)
            && !eyes.Poll(now.AddMinutes(30), TimeSpan.FromMinutes(4)) && !eyes.Poll(now.AddMinutes(49), none) && eyes.Poll(now.AddMinutes(50), none));

        // Батарея: о каждом пороге — один раз, пока заряд от него не уйдёт.
        var battery = new Island.Core.Status.BatteryWatch { LowLevel = 20, ChargedLevel = 80 };
        var events = new List<Island.Core.Status.BatteryEvent>
        {
            battery.Update(true, 55, false),
            battery.Update(true, 21, false),
            battery.Update(true, 20, false),
            battery.Update(true, 19, false),
            battery.Update(true, 10, false),
            battery.Update(true, 9, false),
            battery.Update(true, 9, true),
            battery.Update(true, 50, true),
            battery.Update(true, 80, true),
            battery.Update(true, 85, true),
            battery.Update(true, 84, false),
            battery.Update(true, 85, true)
        };
        Check("Батарея: мало → критично → зарядка → заряжено, без повторов", events.SequenceEqual(
        [
            Island.Core.Status.BatteryEvent.None, Island.Core.Status.BatteryEvent.None, Island.Core.Status.BatteryEvent.Low, Island.Core.Status.BatteryEvent.None,
            Island.Core.Status.BatteryEvent.Critical, Island.Core.Status.BatteryEvent.None, Island.Core.Status.BatteryEvent.PluggedIn, Island.Core.Status.BatteryEvent.None,
            Island.Core.Status.BatteryEvent.Charged, Island.Core.Status.BatteryEvent.None, Island.Core.Status.BatteryEvent.None, Island.Core.Status.BatteryEvent.Charged
        ]));
        var desktop = new Island.Core.Status.BatteryWatch();
        Check("Батарея: без батареи и при запуске на полном заряде — тишина",
            desktop.Update(false, 0, false) == Island.Core.Status.BatteryEvent.None && desktop.Update(true, 100, true) == Island.Core.Status.BatteryEvent.None
            && new Island.Core.Status.BatteryWatch().Update(true, 15, false) == Island.Core.Status.BatteryEvent.Low);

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

        var detector = new BeatDetector();
        var shaker = new LiquidEdge();
        var samples = new double[LiquidEdge.Nodes];
        var hits = 0;
        var sways = new List<double>();
        for (var frame = 0; frame < 120; frame++)
        {
            if (detector.Step(frame % 30 == 0 ? 0.85 : 0.04, 1d / 60))
            {
                hits++;
                shaker.Beat(detector.Strength);
            }
            shaker.Step(1d / 60);
            shaker.Fill(samples);
            if (frame % 30 == 3)
                sways.Add(samples[15] - samples[32]);
        }
        Check("Шейкер: четыре удара, гребень меняет сторону", hits == 4 && sways[0] > 1 && sways[1] < -1 && sways[2] > 1 && sways[3] < -1);
        for (var i = 0; i < 300; i++)
            shaker.Step(1d / 60);
        Check("Шейкер: в тишине кромка останавливается", !shaker.IsActive);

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

        var (updateSecret, updateOpen) = UpdateSignature.CreateKeyPair();
        var release = new Version(2, 1, 0);
        const string digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var signed = UpdateSignature.Sign(updateSecret, release, digest);
        Check("Обновление: своя подпись принята", UpdateSignature.Verify(release, digest.ToUpperInvariant(), signed, updateOpen));
        Check("Обновление: другой файл или версия отвергнуты",
            !UpdateSignature.Verify(release, digest.Replace('0', '1'), signed, updateOpen) && !UpdateSignature.Verify(new Version(2, 2, 0), digest, signed, updateOpen));
        Check("Обновление: без подписи и с чужой подписью отвергнуто",
            !UpdateSignature.Verify(release, digest, null, updateOpen) && !UpdateSignature.Verify(release, digest, "", updateOpen)
            && !UpdateSignature.Verify(release, digest, "не подпись", updateOpen) && !UpdateSignature.Verify(release, digest, signed));
        Check("Обновление: чужой ключ пакеты не подписывает", !UpdateSignature.Verify(release, digest, signed, "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAErkR1dUTq8KmHSZ+r1XUh1wJutfMp+uLObes9Dx/dMKeb12s54UWpgnLimhSJ1VgBJ4j4mVSA+s8LdNNEwLFowA=="));
        Check("Обновление: версия из метки", UpdateSignature.TryVersion("v2.1.0", out var tagged) && tagged == release && !UpdateSignature.TryVersion("latest", out _));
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

            TestProfile(folder);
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

    private static void TestProfile(string folder)
    {
        using var source = new IslandDatabase(Path.Combine(folder, "source", "island.db"));
        using var target = new IslandDatabase(Path.Combine(folder, "target", "island.db"));
        var settings = new Island.Core.Settings.IslandSettings { Position = "right", BeatStrength = 1.4 };
        var local = new Island.Core.Settings.SettingsStore(Path.Combine(folder, "target", "settings.json"));
        local.Current.WeatherPlace = "Санкт-Петербург";
        var notes = new NoteStore(source);
        var id = notes.Save(null, "Список", "Два пункта");
        var deleted = notes.Delete(id)!;
        notes.Save(null, deleted.Title, deleted.Body);
        Check("Заметки: удалённую запись можно восстановить", notes.List() is [{ Title: "Список", Body: "Два пункта" }]);
        new SnippetStore(source).Save(null, "Приветствие", "Привет!");
        new NoteStore(target).Save(null, "Местная", "Остаётся");
        var clips = new ClipboardStore(source);
        byte[] samplePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 4, 3, 2, 1];
        clips.AddImage(samplePng);
        clips.AddText("Закреплено");
        clips.SetPinned(clips.Search("Закреплено")[0].Id, true);
        var path = Path.Combine(folder, "profile.zip");
        ProfileArchive.Export(path, source.Path, settings, false);
        using (var zip = System.IO.Compression.ZipFile.OpenRead(path))
            Check("Перенос: буфер исключён из архива по умолчанию", !zip.Entries.Any(e => e.FullName.StartsWith("clipboard/")));
        ProfileArchive.Export(path, source.Path, settings, true);
        ProfileArchive.Import(path, target.Path, false);
        var imported = new ClipboardStore(target);
        Check("Перенос: импорт буфера тоже требует выбора", imported.Count() == 0);
        ProfileArchive.ApplyPending(target, local);
        local.Load();
        Check("Перенос: панель восстановлена, локальная настройка сохранена", local.Current.Position == "right" && local.Current.BeatStrength == 1.4 && local.Current.WeatherPlace == "Санкт-Петербург");
        ProfileArchive.Import(path, target.Path, true);
        ProfileArchive.Import(path, target.Path, true);
        Check("Перенос: объединение без дублей", new NoteStore(target).List().Count == 2 && new SnippetStore(target).List().Count == 1 && imported.Count() == 2);
        Check("Перенос: закрепление и файл картинки", imported.Search("Закреплено")[0].Pinned && File.ReadAllBytes(imported.Search(null, "image")[0].ImagePath!).SequenceEqual(samplePng));
        using (var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Update))
            zip.Entries.First(e => e.FullName.EndsWith(".png")).Delete();
        using var empty = new IslandDatabase(Path.Combine(folder, "empty", "island.db"));
        try { ProfileArchive.Import(path, empty.Path, true); }
        catch (InvalidDataException) { }
        Check("Перенос: повреждённый архив оставляет базу прежней", new NoteStore(empty).List().Count == 0 && new KeyValueStore(empty).Get("profile.pendingPanel") is null);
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

        using (var ratesDatabase = new IslandDatabase(Path.Combine(folder, "rates.db")))
        {
            var store = new KeyValueStore(ratesDatabase);
            var rates = new Island.Platform.Widgets.CurrencyRates(store);
            Check("Курсы валют: до загрузки пересчёта нет", !rates.TryConvert(1, "USD", "EUR", out _) && rates.Updated is null);
            var loaded = await rates.EnsureAsync();
            var hasRub = rates.TryConvert(100, "USD", "RUB", out var rubles);
            var hasEur = rates.TryConvert(100, "EUR", "USD", out var dollars);
            Check($"Курсы валют: 100 USD = {rubles:0.00} RUB, 100 EUR = {dollars:0.00} USD", loaded && rates.IsFresh && hasRub && rubles > 1000 && hasEur && dollars is > 50 and < 300);
            Check("Курсы валют: туда и обратно сходится", rates.TryConvert(rubles, "rub", "usd", out var back) && Math.Abs(back - 100) < 1e-6 && !rates.TryConvert(1, "USD", "ZZZ", out _));
            var offline = new Island.Platform.Widgets.CurrencyRates(store);
            Check("Курсы валют: кэш в базе работает без сети", offline.TryConvert(100, "USD", "RUB", out var cachedRubles) && Math.Abs(cachedRubles - rubles) < 1e-6);
        }

        Check("Курсы валют: разбор ответа", Island.Platform.Widgets.CurrencyRates.Parse("{\"result\":\"success\",\"rates\":{\"USD\":1,\"EUR\":0.5,\"BAD\":\"x\",\"NEG\":-1}}") is { Count: 2 } parsedRates && parsedRates["eur"] == 0.5
            && Island.Platform.Widgets.CurrencyRates.Parse("{\"result\":\"error\"}").Count == 0);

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

        // «Не спать»: запрос питания создаётся и снимается, срок истекает сам.
        using (var awake = new Island.Platform.Power.KeepAwake())
        {
            var started = DateTime.Now;
            var on = awake.Start(TimeSpan.FromMinutes(1), keepDisplay: true, started);
            Check("Не спать: режим включается со сроком", on && awake.IsOn && awake.Until == started.AddMinutes(1));
            Check("Не спать: срок вышел — режим снят", !awake.Poll(started.AddSeconds(59)) && awake.Poll(started.AddSeconds(61)) && !awake.IsOn && awake.Until is null);
            Check("Не спать: без срока и повторный запуск", awake.Start(null, keepDisplay: false, started) && awake.Start(null, keepDisplay: true, started) && awake.Until is null && !awake.Poll(started.AddDays(30)));
            awake.Stop();
            Check("Не спать: выключение", !awake.IsOn);
        }

        var windows = OpenWindows.List();
        Console.WriteLine($"  ·  Открытые окна: {windows.Count}{(windows.Count > 0 ? ", например «" + (windows[0].Title.Length > 40 ? windows[0].Title[..40] + "…" : windows[0].Title) + "» (" + windows[0].Process + ")" : "")}");
        Check("Окна: у каждого есть заголовок, свои окна не показываются", windows.All(window => window.Title.Length > 0 && window.Handle != IntPtr.Zero)
            && OpenWindows.Search("zzqq-нет-такого-окна-12345", 3).Count == 0 && !OpenWindows.Activate(IntPtr.Zero));
        Check("Процессы: системные защищены, несуществующих нет", ProcessControl.Find("explorer").Count == 0 && ProcessControl.Find("csrss").Count == 0
            && ProcessControl.Kill("explorer") == 0 && ProcessControl.Kill("svchost") == 0 && ProcessControl.Find("zzqq-no-such-app").Count == 0 && ProcessControl.Kill("zzqq-no-such-app") == 0);
        var idle = LocalMachine.IdleTime();
        var addresses = LocalMachine.Addresses();
        Console.WriteLine($"  ·  Адреса в сети: {(addresses.Count == 0 ? "нет" : string.Join(", ", addresses.Select(item => item.Adapter)))}, без ввода {idle.TotalSeconds:0} с");
        Check("Простой и адреса читаются", idle >= TimeSpan.Zero && idle < TimeSpan.FromDays(30) && addresses.All(item => System.Net.IPAddress.TryParse(item.Address, out _)));
        var microphone = new EndpointVolume(capture: true);
        Console.WriteLine($"  ·  Микрофон по умолчанию: {(microphone.Available ? (microphone.GetMute() ? "выключен" : "включён") : "не найден")}");

        // Уборка памяти: мусор реально уходит из кучи, без принудительной выгрузки рабочего набора.
        var junk = Enumerable.Range(0, 200).Select(_ => new byte[100_000]).ToList();
        junk.Clear();
        var workingBefore = Environment.WorkingSet;
        var trim = Island.Platform.Power.MemoryTrim.Run(deep: true);
        var workingAfter = Environment.WorkingSet;
        Check($"Память: полная уборка за {trim.Milliseconds:0} мс, куча {trim.HeapBefore / 1048576.0:0.0} → {trim.HeapAfter / 1048576.0:0.0} МБ, рабочий набор {workingBefore / 1048576.0:0} → {workingAfter / 1048576.0:0} МБ",
            trim.HeapAfter < trim.HeapBefore && workingAfter <= workingBefore + 8 * 1048576 && trim.Milliseconds < 2000);
        var light = Island.Platform.Power.MemoryTrim.Run(deep: false);
        Check($"Память: лёгкая уборка за {light.Milliseconds:0} мс, после неё всё работает", light.Milliseconds < 2000 && OpenWindows.List().Count >= 0 && Generators.Password(12).Length == 12);

        var bin = Island.Platform.Power.SystemPower.RecycleBin();
        Check($"Корзина: {(bin is { } content ? $"объектов {content.Items}, {content.Bytes / 1048576.0:0.0} МБ" : "не читается")}", bin is { Items: >= 0, Bytes: >= 0 });
        var power = Island.Platform.Status.SystemStatusReader.Capture();
        Console.WriteLine($"  ·  Батарея: {(power.HasBattery ? $"{power.BatteryPercent}%, {(power.IsCharging ? "от сети" : "от батареи")}" : "нет")}");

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
