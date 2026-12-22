using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Island.Core.Commands;

/// <summary>Готовый ответ командной строки: показывается первой строкой, Enter копирует.</summary>
/// <param name="Copy">Что попадёт в буфер.</param>
/// <param name="Icon">calendar, clock, color, number или dice — значок подбирает приложение.</param>
/// <param name="Color">Цвет «#RRGGBB» для образца рядом со строкой.</param>
public sealed record QuickAnswer(string Title, string Subtitle, string Copy, string Icon, string? Color = null);

/// <summary>
/// Мгновенные ответы без сети: даты («дней до 31.12», «через 45 дней», «неделя»), время в другом
/// городе («время в токио»), цвета («#ff8800», «rgb(255,136,0)»), системы счисления
/// («255 в hex», «0xff») и случай («монетка», «кубик», «случайное 1-100»).
/// </summary>
public static partial class QuickAnswers
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    private static readonly string[] Months = ["январ", "феврал", "март", "апрел", "ма", "июн", "июл", "август", "сентябр", "октябр", "ноябр", "декабр"];

    private static readonly ConcurrentDictionary<string, TimeZoneInfo?> TimeZones = new(StringComparer.Ordinal);

    public static IReadOnlyList<QuickAnswer> Find(string input, DateTime now)
    {
        var text = Spaces().Replace(input.Trim().ToLowerInvariant().Replace('ё', 'е'), " ").TrimEnd('?', '.', '!').Trim();
        if (text.Length < 2)
            return [];

        var answers = new List<QuickAnswer>();
        if (Dates(text, now) is { } date)
            answers.Add(date);
        if (WorldTime(text, now) is { } time)
            answers.Add(time);
        answers.AddRange(Colors(text));
        if (Bases(text) is { } number)
            answers.Add(number);
        if (Chance(text) is { } chance)
            answers.Add(chance);
        return answers;
    }

    // ── Даты ─────────────────────────────────────────────────────────────────

    private static QuickAnswer? Dates(string text, DateTime now)
    {
        var today = now.Date;
        if (text is "сегодня" or "дата" or "today" or "date" or "какое сегодня число" or "какой сегодня день")
            return Day(today, "Сегодня", today);

        if (text is "неделя" or "номер недели" or "какая неделя" or "week")
        {
            var week = ISOWeek.GetWeekOfYear(today);
            var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
            return new QuickAnswer($"Неделя {week}", $"{monday.ToString("d MMMM", Russian)} — {monday.AddDays(6).ToString("d MMMM", Russian)} · день года {today.DayOfYear}", week.ToString(CultureInfo.InvariantCulture), "calendar");
        }

        // «через 45 дней», «10 дней назад», «in 3 weeks».
        var shift = Shift().Match(text);
        if (shift.Success)
        {
            if (!int.TryParse(shift.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var amount))
                return null;
            var back = shift.Groups["back"].Success;
            if (amount > 100000 || (!back && !shift.Groups["in"].Success))
                return null;

            var unit = shift.Groups["unit"].Value;
            var signed = back ? -amount : amount;
            if (!TryShiftDate(today, unit[0], signed, out var target))
                return null;
            return Day(target, back ? $"{amount} {unit} назад" : $"Через {amount} {unit}", today);
        }

        var until = Until().Match(text);
        if (until.Success && TryDate(until.Groups["date"].Value, today, future: true, out var goal))
        {
            var days = (goal - today).Days;
            var weeks = days / 7;
            var detail = goal.ToString("d MMMM yyyy, dddd", Russian) + (weeks > 0 ? $" · {Plural(weeks, "неделя", "недели", "недель")}{(days % 7 > 0 ? " и " + Plural(days % 7, "день", "дня", "дней") : "")}" : "");
            return new QuickAnswer(days == 0 ? "Это сегодня" : $"До {goal.ToString("d MMMM", Russian)} — {Plural(days, "день", "дня", "дней")}", detail, days.ToString(CultureInfo.InvariantCulture), "calendar");
        }

        var weekday = Weekday().Match(text);
        if (weekday.Success && TryDate(weekday.Groups["date"].Value, today, future: false, out var asked))
            return Day(asked, asked.ToString("d MMMM yyyy", Russian), today);

        return null;
    }

    private static bool TryShiftDate(DateTime origin, char unitKind, int signed, out DateTime target)
    {
        target = default;
        switch (unitKind)
        {
            case 'н' or 'w':
                return TryAddDays(origin, (long)signed * 7, out target);
            case 'м' or 'm':
            {
                var totalMonths = (long)(origin.Year - 1) * 12 + (origin.Month - 1) + signed;
                if (totalMonths < 0 || totalMonths > 9999L * 12 - 1)
                    return false;
                target = origin.AddMonths(signed);
                return true;
            }
            case 'г' or 'л' or 'y':
            {
                var year = (long)origin.Year + signed;
                if (year < 1 || year > 9999)
                    return false;
                target = origin.AddYears(signed);
                return true;
            }
            default:
                return TryAddDays(origin, signed, out target);
        }
    }

    private static bool TryAddDays(DateTime origin, long days, out DateTime target)
    {
        var minDays = (DateTime.MinValue - origin).TotalDays;
        var maxDays = (DateTime.MaxValue.Date - origin).TotalDays;
        if (days < minDays || days > maxDays)
        {
            target = default;
            return false;
        }

        target = origin.AddDays(days);
        return true;
    }

    private static QuickAnswer Day(DateTime date, string label, DateTime today)
    {
        var days = (date - today).Days;
        var distance = days == 0 ? "сегодня" : days > 0 ? "через " + Plural(days, "день", "дня", "дней") : Plural(-days, "день", "дня", "дней") + " назад";
        var title = $"{label} — {date.ToString("d MMMM yyyy, dddd", Russian)}";
        return new QuickAnswer(title, $"{distance} · неделя {ISOWeek.GetWeekOfYear(date)}", date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture), "calendar");
    }

    /// <summary>«31.12», «31.12.2027», «31 декабря», «8 марта 2027», «31 dec», «december 31», «новый год».</summary>
    /// <param name="future">Дата без года, которая уже прошла, переносится на следующий год.</param>
    public static bool TryDate(string text, DateTime today, bool future, out DateTime date)
    {
        date = default;
        text = text.Trim().ToLowerInvariant().Replace('ё', 'е');
        if (text is "нового года" or "новый год" or "нг" or "new year")
        {
            date = new DateTime(today.Year + 1, 1, 1);
            return true;
        }

        int day, month;
        var year = 0;
        var numeric = NumericDate().Match(text);
        if (numeric.Success)
        {
            day = int.Parse(numeric.Groups[1].Value, CultureInfo.InvariantCulture);
            month = int.Parse(numeric.Groups[2].Value, CultureInfo.InvariantCulture);
            if (numeric.Groups[3].Success)
                year = int.Parse(numeric.Groups[3].Value, CultureInfo.InvariantCulture);
        }
        else if (WordDate().Match(text) is { Success: true } worded)
        {
            day = int.Parse(worded.Groups[1].Value, CultureInfo.InvariantCulture);
            month = ParseMonth(worded.Groups[2].Value);
            if (worded.Groups[3].Success)
                year = int.Parse(worded.Groups[3].Value, CultureInfo.InvariantCulture);
        }
        else if (MonthFirstDate().Match(text) is { Success: true } monthFirst)
        {
            month = ParseMonth(monthFirst.Groups[1].Value);
            day = int.Parse(monthFirst.Groups[2].Value, CultureInfo.InvariantCulture);
            if (monthFirst.Groups[3].Success)
                year = int.Parse(monthFirst.Groups[3].Value, CultureInfo.InvariantCulture);
        }
        else
        {
            return false;
        }

        if (year is > 0 and < 100)
            year += 2000;
        var explicitYear = year > 0;
        if (!explicitYear)
            year = today.Year;

        if (month is < 1 or > 12 || year is < 1900 or > 2200 || day < 1)
            return false;

        // «до 29.02» без указанного года переносится на ближайший будущий високосный год.
        if (future && !explicitYear && month == 2 && day == 29)
        {
            while (year <= 2200 && (!DateTime.IsLeapYear(year) || new DateTime(year, 2, 29) < today))
                year++;
            if (year > 2200)
                return false;
            date = new DateTime(year, 2, 29);
            return true;
        }

        if (day > DateTime.DaysInMonth(year, month))
            return false;

        date = new DateTime(year, month, day);
        if (future && !explicitYear && date < today)
        {
            var nextYear = year + 1;
            if (nextYear > 2200)
                return false;
            date = new DateTime(nextYear, month, Math.Min(day, DateTime.DaysInMonth(nextYear, month)));
        }

        return true;
    }

    private static int ParseMonth(string name)
    {
        var english = name switch
        {
            "jan" or "january" => 1,
            "feb" or "february" => 2,
            "mar" or "march" => 3,
            "apr" or "april" => 4,
            "may" => 5,
            "jun" or "june" => 6,
            "jul" or "july" => 7,
            "aug" or "august" => 8,
            "sep" or "sept" or "september" => 9,
            "oct" or "october" => 10,
            "nov" or "november" => 11,
            "dec" or "december" => 12,
            _ => 0
        };
        if (english > 0)
            return english;

        // «ма» — май: «мая», «май»; «март» проверяется раньше и не путается с ним.
        return Array.FindIndex(Months, stem => stem == "ма" ? name is "май" or "мая" or "мае" : name.StartsWith(stem, StringComparison.Ordinal)) + 1;
    }

    public static string Plural(int count, string one, string few, string many)
    {
        var tail = Math.Abs(count) % 100;
        var last = tail % 10;
        var word = tail is >= 11 and <= 14 ? many : last == 1 ? one : last is >= 2 and <= 4 ? few : many;
        return $"{count} {word}";
    }

    // ── Время в другом городе ────────────────────────────────────────────────

    private static readonly (string Name, string Zone, string[] Stems)[] Cities =
    [
        ("Москва", "Russian Standard Time", ["москв", "moscow", "мск"]),
        ("Санкт-Петербург", "Russian Standard Time", ["санкт-петербург", "санкт петербург", "петербург", "питер", "спб", "st petersburg", "saint petersburg", "spb"]),
        ("Калининград", "Kaliningrad Standard Time", ["калининград", "kaliningrad"]),
        ("Самара", "Russia Time Zone 3", ["самар", "samara"]),
        ("Екатеринбург", "Ekaterinburg Standard Time", ["екатеринбург", "екб", "yekaterinburg", "ekaterinburg"]),
        ("Челябинск", "Ekaterinburg Standard Time", ["челябинск", "chelyabinsk"]),
        ("Пермь", "Ekaterinburg Standard Time", ["пермь", "перми", "perm"]),
        ("Уфа", "Ekaterinburg Standard Time", ["уф", "ufa"]),
        ("Омск", "Omsk Standard Time", ["омск", "omsk"]),
        ("Новосибирск", "N. Central Asia Standard Time", ["новосибирск", "novosibirsk"]),
        ("Красноярск", "North Asia Standard Time", ["красноярск", "krasnoyarsk"]),
        ("Иркутск", "North Asia East Standard Time", ["иркутск", "irkutsk"]),
        ("Владивосток", "Vladivostok Standard Time", ["владивосток", "vladivostok"]),
        ("Хабаровск", "Vladivostok Standard Time", ["хабаровск", "khabarovsk"]),
        ("Лондон", "GMT Standard Time", ["лондон", "london"]),
        ("Лиссабон", "GMT Standard Time", ["лиссабон", "lisbon"]),
        ("Берлин", "W. Europe Standard Time", ["берлин", "berlin"]),
        ("Амстердам", "W. Europe Standard Time", ["амстердам", "amsterdam"]),
        ("Рим", "W. Europe Standard Time", ["рим", "rome"]),
        ("Вена", "W. Europe Standard Time", ["вена", "вене", "вену", "vienna"]),
        ("Цюрих", "W. Europe Standard Time", ["цюрих", "zurich"]),
        ("Стокгольм", "W. Europe Standard Time", ["стокгольм", "stockholm"]),
        ("Париж", "Romance Standard Time", ["париж", "paris"]),
        ("Мадрид", "Romance Standard Time", ["мадрид", "madrid"]),
        ("Брюссель", "Romance Standard Time", ["брюссел", "brussels"]),
        ("Барселона", "Romance Standard Time", ["барселон", "barcelona"]),
        ("Варшава", "Central European Standard Time", ["варшав", "warsaw"]),
        ("Белград", "Central European Standard Time", ["белград", "belgrade"]),
        ("Прага", "Central European Standard Time", ["праг", "prague"]),
        ("Будапешт", "Central European Standard Time", ["будапешт", "budapest"]),
        ("Киев", "FLE Standard Time", ["киев", "kyiv", "kiev"]),
        ("Хельсинки", "FLE Standard Time", ["хельсинки", "helsinki"]),
        ("Рига", "FLE Standard Time", ["риг", "riga"]),
        ("Вильнюс", "FLE Standard Time", ["вильнюс", "vilnius"]),
        ("Таллин", "FLE Standard Time", ["таллин", "tallinn"]),
        ("Минск", "Belarus Standard Time", ["минск", "minsk"]),
        ("Стамбул", "Turkey Standard Time", ["стамбул", "istanbul"]),
        ("Анкара", "Turkey Standard Time", ["анкар", "ankara"]),
        ("Анталия", "Turkey Standard Time", ["антали", "анталь", "antalya"]),
        ("Тель-Авив", "Israel Standard Time", ["тель-авив", "тель авив", "tel aviv"]),
        ("Иерусалим", "Israel Standard Time", ["иерусалим", "jerusalem"]),
        ("Каир", "Egypt Standard Time", ["каир", "cairo"]),
        ("Дубай", "Arabian Standard Time", ["дуба", "dubai"]),
        ("Абу-Даби", "Arabian Standard Time", ["абу-даби", "абу даби", "abu dhabi"]),
        ("Тбилиси", "Georgian Standard Time", ["тбилис", "tbilisi"]),
        ("Батуми", "Georgian Standard Time", ["батуми", "batumi"]),
        ("Ереван", "Caucasus Standard Time", ["ереван", "yerevan"]),
        ("Баку", "Azerbaijan Standard Time", ["баку", "baku"]),
        ("Ташкент", "West Asia Standard Time", ["ташкент", "tashkent"]),
        ("Алматы", "West Asia Standard Time", ["алмат", "almaty"]),
        ("Астана", "West Asia Standard Time", ["астан", "astana"]),
        ("Бишкек", "Central Asia Standard Time", ["бишкек", "bishkek"]),
        ("Дели", "India Standard Time", ["дели", "delhi"]),
        ("Мумбаи", "India Standard Time", ["мумба", "mumbai"]),
        ("Гоа", "India Standard Time", ["гоа", "goa"]),
        ("Бангкок", "SE Asia Standard Time", ["бангкок", "bangkok"]),
        ("Пхукет", "SE Asia Standard Time", ["пхукет", "phuket"]),
        ("Ханой", "SE Asia Standard Time", ["хано", "hanoi"]),
        ("Хошимин", "SE Asia Standard Time", ["хошимин", "ho chi minh"]),
        ("Пекин", "China Standard Time", ["пекин", "beijing"]),
        ("Шанхай", "China Standard Time", ["шанха", "shanghai"]),
        ("Гонконг", "China Standard Time", ["гонконг", "hong kong"]),
        ("Сингапур", "Singapore Standard Time", ["сингапур", "singapore"]),
        ("Бали", "Singapore Standard Time", ["бали", "bali"]),
        ("Куала-Лумпур", "Singapore Standard Time", ["куала-лумпур", "куала лумпур", "kuala lumpur"]),
        ("Токио", "Tokyo Standard Time", ["токио", "tokyo"]),
        ("Сеул", "Korea Standard Time", ["сеул", "seoul"]),
        ("Сидней", "AUS Eastern Standard Time", ["сидне", "sydney"]),
        ("Мельбурн", "AUS Eastern Standard Time", ["мельбурн", "melbourne"]),
        ("Нью-Йорк", "Eastern Standard Time", ["нью-йорк", "нью йорк", "new york", "nyc"]),
        ("Вашингтон", "Eastern Standard Time", ["вашингтон", "washington"]),
        ("Торонто", "Eastern Standard Time", ["торонто", "toronto"]),
        ("Майами", "Eastern Standard Time", ["майами", "miami"]),
        ("Бостон", "Eastern Standard Time", ["бостон", "boston"]),
        ("Чикаго", "Central Standard Time", ["чикаго", "chicago"]),
        ("Даллас", "Central Standard Time", ["даллас", "dallas"]),
        ("Хьюстон", "Central Standard Time", ["хьюстон", "houston"]),
        ("Денвер", "Mountain Standard Time", ["денвер", "denver"]),
        ("Лос-Анджелес", "Pacific Standard Time", ["лос-анджелес", "лос анджелес", "los angeles"]),
        ("Сан-Франциско", "Pacific Standard Time", ["сан-франциско", "сан франциско", "san francisco"]),
        ("Сиэтл", "Pacific Standard Time", ["сиэтл", "seattle"]),
        ("Ванкувер", "Pacific Standard Time", ["ванкувер", "vancouver"]),
        ("Лас-Вегас", "Pacific Standard Time", ["лас-вегас", "лас вегас", "las vegas"]),
        ("Сан-Паулу", "E. South America Standard Time", ["сан-паулу", "сан паулу", "sao paulo"]),
        ("Рио-де-Жанейро", "E. South America Standard Time", ["рио-де-жанейро", "рио де жанейро", "рио", "rio"]),
        ("UTC", "UTC", ["utc", "гринвич", "gmt"])
    ];

    private static TimeZoneInfo? ResolveZone(string id) =>
        TimeZones.GetOrAdd(id, static key => TimeZoneInfo.TryFindSystemTimeZoneById(key, out var info) ? info : null);

    private static QuickAnswer? WorldTime(string text, DateTime now)
    {
        var match = TimeIn().Match(text);
        if (!match.Success)
            return null;

        var place = (match.Groups["a"].Success ? match.Groups["a"].Value : match.Groups["b"].Value).Trim();
        foreach (var (name, zone, stems) in Cities)
        {
            if (!stems.Any(stem => place.StartsWith(stem, StringComparison.Ordinal) && place.Length - stem.Length <= 3))
                continue;

            var tz = ResolveZone(zone);
            if (tz is null)
                return null;

            try
            {
                var there = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local, tz);
                var hours = (there - now).TotalHours;
                var difference = Math.Abs(hours) < 0.01 ? "как у вас" : $"{(hours > 0 ? "+" : "−")}{Math.Abs(hours).ToString("0.#", Russian)} ч от вашего времени";
                return new QuickAnswer($"{name} — {there:HH:mm}", $"{there.ToString("dddd, d MMMM", Russian)} · {difference}", there.ToString("HH:mm", CultureInfo.InvariantCulture), "clock");
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        return null;
    }

    // ── Цвета ────────────────────────────────────────────────────────────────

    private static IEnumerable<QuickAnswer> Colors(string text)
    {
        if (!TryColor(text, out var r, out var g, out var b))
            yield break;

        var hex = $"#{r:X2}{g:X2}{b:X2}";
        var (h, s, l) = ToHsl(r, g, b);
        var rgb = $"rgb({r}, {g}, {b})";
        var hsl = $"hsl({h}, {s}%, {l}%)";
        yield return new QuickAnswer(hex, "HEX · Enter — скопировать", hex, "color", hex);
        yield return new QuickAnswer(rgb, "RGB · Enter — скопировать", rgb, "color", hex);
        yield return new QuickAnswer(hsl, "HSL · Enter — скопировать", hsl, "color", hex);
    }

    public static bool TryColor(string text, out int r, out int g, out int b)
    {
        r = g = b = 0;
        var hex = Hex().Match(text);
        if (hex.Success)
        {
            var digits = hex.Groups[1].Value;
            if (digits.Length == 3)
                digits = string.Concat(digits.Select(digit => $"{digit}{digit}"));
            r = System.Convert.ToInt32(digits[..2], 16);
            g = System.Convert.ToInt32(digits[2..4], 16);
            b = System.Convert.ToInt32(digits[4..6], 16);
            return true;
        }

        var rgb = Rgb().Match(text);
        if (rgb.Success)
        {
            r = int.Parse(rgb.Groups[1].Value, CultureInfo.InvariantCulture);
            g = int.Parse(rgb.Groups[2].Value, CultureInfo.InvariantCulture);
            b = int.Parse(rgb.Groups[3].Value, CultureInfo.InvariantCulture);
            return r <= 255 && g <= 255 && b <= 255;
        }

        var hsl = Hsl().Match(text);
        if (!hsl.Success)
            return false;

        var hue = int.Parse(hsl.Groups[1].Value, CultureInfo.InvariantCulture);
        var saturation = int.Parse(hsl.Groups[2].Value, CultureInfo.InvariantCulture);
        var lightness = int.Parse(hsl.Groups[3].Value, CultureInfo.InvariantCulture);
        if (hue > 360 || saturation > 100 || lightness > 100)
            return false;

        (r, g, b) = FromHsl(hue, saturation / 100.0, lightness / 100.0);
        return true;
    }

    public static (int H, int S, int L) ToHsl(int r, int g, int b)
    {
        double red = r / 255.0, green = g / 255.0, blue = b / 255.0;
        var max = Math.Max(red, Math.Max(green, blue));
        var min = Math.Min(red, Math.Min(green, blue));
        var light = (max + min) / 2;
        if (max - min < 1e-9)
            return (0, 0, (int)Math.Round(light * 100));

        var delta = max - min;
        var saturation = light > 0.5 ? delta / (2 - max - min) : delta / (max + min);
        double hue;
        if (max == red)
            hue = (green - blue) / delta + (green < blue ? 6 : 0);
        else if (max == green)
            hue = (blue - red) / delta + 2;
        else
            hue = (red - green) / delta + 4;
        return ((int)Math.Round(hue * 60) % 360, (int)Math.Round(saturation * 100), (int)Math.Round(light * 100));
    }

    private static (int R, int G, int B) FromHsl(double hue, double saturation, double light)
    {
        var chroma = (1 - Math.Abs(2 * light - 1)) * saturation;
        var sector = hue / 60 % 6;
        var second = chroma * (1 - Math.Abs(sector % 2 - 1));
        var (red, green, blue) = (int)sector switch
        {
            0 => (chroma, second, 0d),
            1 => (second, chroma, 0d),
            2 => (0d, chroma, second),
            3 => (0d, second, chroma),
            4 => (second, 0d, chroma),
            _ => (chroma, 0d, second)
        };
        var lift = light - chroma / 2;
        return ((int)Math.Round((red + lift) * 255), (int)Math.Round((green + lift) * 255), (int)Math.Round((blue + lift) * 255));
    }

    // ── Системы счисления ────────────────────────────────────────────────────

    private static QuickAnswer? Bases(string text)
    {
        ulong value;
        string target;
        var prefixed = Prefixed().Match(text);
        try
        {
            if (prefixed.Success)
            {
                var radix = prefixed.Groups[1].Value switch { "x" => 16, "b" => 2, _ => 8 };
                value = System.Convert.ToUInt64(prefixed.Groups[2].Value, radix);
                target = "dec";
            }
            else if (ToBase().Match(text) is { Success: true } asked)
            {
                value = ulong.Parse(asked.Groups["v"].Value, CultureInfo.InvariantCulture);
                target = asked.Groups["t"].Value;
            }
            else
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            return null;
        }

        var hex = "0x" + value.ToString("X", CultureInfo.InvariantCulture);
        var binary = "0b" + value.ToString("B", CultureInfo.InvariantCulture);
        var octal = "0o" + ToOctal(value);
        var plain = value.ToString(CultureInfo.InvariantCulture);
        var main = target[0] switch
        {
            'h' or 'ш' or '1' => hex,
            'b' or 'д' or '2' => binary,
            'o' or 'в' or '8' => octal,
            _ => plain
        };
        var rest = new[] { plain, hex, binary, octal }.Where(item => item != main);
        var copy = main.StartsWith("0x", StringComparison.Ordinal) || main.StartsWith("0b", StringComparison.Ordinal) || main.StartsWith("0o", StringComparison.Ordinal) ? main[2..] : main;
        return new QuickAnswer((prefixed.Success ? prefixed.Value : plain) + " = " + main, string.Join(" · ", rest), copy, "number");
    }

    private static string ToOctal(ulong value)
    {
        if (value == 0)
            return "0";

        Span<char> buffer = stackalloc char[22];
        var pos = buffer.Length;
        while (value > 0)
        {
            buffer[--pos] = (char)('0' + (value & 7));
            value >>= 3;
        }

        return new string(buffer[pos..]);
    }

    // ── Случай ───────────────────────────────────────────────────────────────

    private static QuickAnswer? Chance(string text)
    {
        if (text is "монетка" or "монета" or "орел или решка" or "орел решка" or "coin" or "flip")
        {
            var heads = Random.Shared.Next(2) == 0;
            return new QuickAnswer(heads ? "Орёл" : "Решка", "Монетка подброшена", heads ? "Орёл" : "Решка", "dice");
        }

        var dice = Dice().Match(text);
        if (dice.Success)
        {
            var sides = dice.Groups["n"].Success ? int.Parse(dice.Groups["n"].Value, CultureInfo.InvariantCulture) : 6;
            if (sides is < 2 or > 1000)
                return null;
            var roll = Random.Shared.Next(1, sides + 1).ToString(CultureInfo.InvariantCulture);
            return new QuickAnswer(roll, $"Кубик на {Plural(sides, "грань", "грани", "граней")}", roll, "dice");
        }

        var range = Range().Match(text);
        if (!range.Success)
            return null;

        var low = range.Groups[2].Success ? long.Parse(range.Groups[1].Value, CultureInfo.InvariantCulture) : 1;
        var high = long.Parse(range.Groups[2].Success ? range.Groups[2].Value : range.Groups[1].Value, CultureInfo.InvariantCulture);
        if (low > high)
            (low, high) = (high, low);
        var picked = Random.Shared.NextInt64(low, high + 1).ToString(CultureInfo.InvariantCulture);
        return new QuickAnswer(picked, $"Случайное число от {low} до {high}", picked, "dice");
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^(?<in>через |in )?(?<n>\d{1,6}) (?<unit>дн[а-я]*|ден[а-я]*|недел[а-я]*|месяц[а-я]*|год[а-я]*|лет|days?|weeks?|months?|years?)(?<back> назад| ago)?$")]
    private static partial Regex Shift();

    [GeneratedRegex(@"^(?:сколько )?(?:(?:дней|осталось|времени) )?(?:осталось )?до (?<date>.+)$|^days (?:until|to|till) (?<date>.+)$")]
    private static partial Regex Until();

    [GeneratedRegex(@"^(?:какой )?(?:день недели|день) (?:будет |был )?(?<date>.+)$")]
    private static partial Regex Weekday();

    [GeneratedRegex(@"^(\d{1,2})[./](\d{1,2})(?:[./](\d{2}|\d{4}))?$")]
    private static partial Regex NumericDate();

    [GeneratedRegex(@"^(\d{1,2}) ([a-zа-я]{3,9})(?: (\d{4}))?(?: года)?$")]
    private static partial Regex WordDate();

    [GeneratedRegex(@"^([a-z]{3,9}) (\d{1,2})(?:,? (\d{4}))?$")]
    private static partial Regex MonthFirstDate();

    [GeneratedRegex(@"^(?:сколько |который час |какое )?(?:сейчас )?(?:время|времени|час) (?:сейчас )?в[о]? (?<a>.+)$|^(?:what )?time (?:is it )?in (?<b>.+)$")]
    private static partial Regex TimeIn();

    [GeneratedRegex(@"^#([0-9a-f]{3}|[0-9a-f]{6})$")]
    private static partial Regex Hex();

    [GeneratedRegex(@"^rgb\(?\s*(\d{1,3})[\s,]+(\d{1,3})[\s,]+(\d{1,3})\s*\)?$")]
    private static partial Regex Rgb();

    [GeneratedRegex(@"^hsl\(?\s*(\d{1,3})[\s,]+(\d{1,3})%?[\s,]+(\d{1,3})%?\s*\)?$")]
    private static partial Regex Hsl();

    [GeneratedRegex(@"^0([xbo])([0-9a-f]{1,64})$")]
    private static partial Regex Prefixed();

    [GeneratedRegex(@"^(?<v>\d{1,20}) (?:(?:в |to |in )(?<t>hex|bin|oct|16|2|8|шестнадцат[а-я]*|двоичн[а-я]*|восьмеричн[а-я]*)|(?<t>hex|bin|oct))$")]
    private static partial Regex ToBase();

    [GeneratedRegex(@"^(?:кубик|кость|dice|roll)(?: d?(?<n>\d{1,4}))?$|^d(?<n>\d{1,4})$")]
    private static partial Regex Dice();

    [GeneratedRegex(@"^(?:случайное(?: число)?|рандом|random)(?: от)? (\d{1,15})(?:(?: до |\s*-\s*|\s+)(\d{1,15}))?$")]
    private static partial Regex Range();
}
