using System.Globalization;

namespace Island.Core.Calendar;

/// <param name="Source">Откуда событие: «Календарь», «Windows», «Напоминание».</param>
public sealed record CalendarEvent(string Title, DateTime Start, DateTime End, bool AllDay, string Location, string Source);

/// <summary>
/// Разбор календаря в формате iCalendar (.ics): так отдают события Google, Outlook, Яндекс
/// и почти любой другой календарь. Повторяющиеся события раскрываются в отдельные встречи
/// внутри запрошенного окна. Поддержаны правила DAILY, WEEKLY (с BYDAY), MONTHLY и YEARLY
/// с INTERVAL, COUNT и UNTIL; сложные правила вроде «второй вторник месяца» идут как ежемесячные.
/// </summary>
public static class Ics
{
    private const int MaxOccurrences = 4000;

    public static List<CalendarEvent> Parse(string text, DateTime from, DateTime to, string source)
    {
        var raw = ReadEvents(text);

        // Перенесённая встреча серии приходит отдельным событием с RECURRENCE-ID:
        // исходное время из серии нужно убрать, иначе встреча задвоится.
        var moved = new HashSet<(string Uid, DateTime Time)>();
        foreach (var item in raw)
        {
            if (item.RecurrenceId is { } original && item.Uid.Length > 0)
                moved.Add((item.Uid, original));
        }

        var result = new List<CalendarEvent>();
        foreach (var item in raw)
        {
            if (item.Start is not { } start)
                continue;

            var length = item.End is { } end && end > start ? end - start : item.AllDay ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1);
            foreach (var occurrence in Occurrences(item, start, to))
            {
                if (occurrence + length < from || occurrence > to)
                    continue;
                if (item.Excluded.Contains(occurrence))
                    continue;
                if (item.RecurrenceId is null && moved.Contains((item.Uid, occurrence)))
                    continue;

                result.Add(new CalendarEvent(item.Title.Length > 0 ? item.Title : "Без названия", occurrence, occurrence + length, item.AllDay, item.Location, source));
            }
        }

        result.Sort((left, right) => left.Start.CompareTo(right.Start));
        return result;
    }

    private static IEnumerable<DateTime> Occurrences(RawEvent item, DateTime start, DateTime windowEnd)
    {
        if (item.Rule.Count == 0 || !item.Rule.TryGetValue("FREQ", out var frequency))
        {
            yield return start;
            yield break;
        }

        var interval = item.Rule.TryGetValue("INTERVAL", out var intervalText) && int.TryParse(intervalText, out var parsed) && parsed > 0 ? parsed : 1;
        var count = item.Rule.TryGetValue("COUNT", out var countText) && int.TryParse(countText, out var limit) ? limit : int.MaxValue;
        var until = item.Rule.TryGetValue("UNTIL", out var untilText) && ParseTime(untilText, null, out var untilTime, out var untilDateOnly)
            ? untilDateOnly ? untilTime.AddDays(1).AddSeconds(-1) : untilTime
            : DateTime.MaxValue;
        var stop = until < windowEnd ? until : windowEnd;

        var days = new List<DayOfWeek>();
        if (frequency == "WEEKLY" && item.Rule.TryGetValue("BYDAY", out var byDay))
        {
            foreach (var token in byDay.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (token.Length >= 2 && DayCodes.TryGetValue(token[^2..], out var day))
                    days.Add(day);
            }
        }

        var produced = 0;
        if (days.Count > 0)
        {
            // Неделя считается с понедельника; внутри неё дни идут по порядку.
            var monday = start.Date.AddDays(-(((int)start.DayOfWeek + 6) % 7));
            days.Sort((left, right) => (((int)left + 6) % 7).CompareTo(((int)right + 6) % 7));
            for (var week = 0; week < MaxOccurrences; week++)
            {
                var weekStart = monday.AddDays(7.0 * interval * week);
                if (weekStart > stop)
                    yield break;

                foreach (var day in days)
                {
                    var occurrence = weekStart.AddDays(((int)day + 6) % 7) + start.TimeOfDay;
                    if (occurrence < start)
                        continue;
                    if (occurrence > stop || produced >= count)
                        yield break;

                    produced++;
                    yield return occurrence;
                }
            }

            yield break;
        }

        for (var step = 0; step < MaxOccurrences && produced < count; step++)
        {
            DateTime occurrence;
            switch (frequency)
            {
                case "DAILY":
                    occurrence = start.AddDays((double)interval * step);
                    break;
                case "WEEKLY":
                    occurrence = start.AddDays(7.0 * interval * step);
                    break;
                case "MONTHLY":
                    occurrence = start.AddMonths(interval * step);
                    if (occurrence.Day != start.Day)
                        continue; // 31-е число есть не в каждом месяце
                    break;
                case "YEARLY":
                    occurrence = start.AddYears(interval * step);
                    if (occurrence.Day != start.Day)
                        continue; // 29 февраля
                    break;
                default:
                    yield return start;
                    yield break;
            }

            if (occurrence > stop)
                yield break;

            produced++;
            yield return occurrence;
        }
    }

    private static List<RawEvent> ReadEvents(string text)
    {
        var events = new List<RawEvent>();
        RawEvent? current = null;
        var nested = 0;
        foreach (var line in Unfold(text))
        {
            if (line.StartsWith("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                current = new RawEvent();
                nested = 0;
                continue;
            }

            if (current is null)
                continue;

            // Внутри события бывает вложенный VALARM со своими DESCRIPTION и SUMMARY.
            if (line.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase))
            {
                nested++;
                continue;
            }

            if (line.StartsWith("END:", StringComparison.OrdinalIgnoreCase))
            {
                if (nested > 0)
                {
                    nested--;
                    continue;
                }

                events.Add(current);
                current = null;
                continue;
            }

            if (nested > 0 || !Split(line, out var name, out var parameters, out var value))
                continue;

            parameters.TryGetValue("TZID", out var zone);
            switch (name)
            {
                case "UID":
                    current.Uid = value;
                    break;
                case "SUMMARY":
                    current.Title = Unescape(value);
                    break;
                case "LOCATION":
                    current.Location = Unescape(value);
                    break;
                case "DTSTART":
                    if (ParseTime(value, zone, out var start, out var dateOnly))
                    {
                        current.Start = start;
                        current.AllDay = dateOnly;
                    }

                    break;
                case "DTEND":
                    if (ParseTime(value, zone, out var end, out _))
                        current.End = end;
                    break;
                case "RECURRENCE-ID":
                    if (ParseTime(value, zone, out var original, out _))
                        current.RecurrenceId = original;
                    break;
                case "EXDATE":
                    foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (ParseTime(part, zone, out var excluded, out _))
                            current.Excluded.Add(excluded);
                    }

                    break;
                case "RRULE":
                    foreach (var pair in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var equals = pair.IndexOf('=');
                        if (equals > 0)
                            current.Rule[pair[..equals].Trim().ToUpperInvariant()] = pair[(equals + 1)..].Trim().ToUpperInvariant();
                    }

                    break;
            }
        }

        return events;
    }

    /// <summary>Длинные строки в файле разбиты: продолжение начинается с пробела или табуляции.</summary>
    private static IEnumerable<string> Unfold(string text)
    {
        string? pending = null;
        foreach (var line in text.Split('\n'))
        {
            var clean = line.TrimEnd('\r');
            if (clean.Length > 0 && (clean[0] == ' ' || clean[0] == '\t'))
            {
                pending += clean[1..];
                continue;
            }

            if (pending is not null)
                yield return pending;
            pending = clean;
        }

        if (pending is not null)
            yield return pending;
    }

    /// <summary>Делит строку «ИМЯ;ПАРАМЕТР=значение:содержимое». Двоеточие внутри кавычек не считается.</summary>
    private static bool Split(string line, out string name, out Dictionary<string, string> parameters, out string value)
    {
        name = "";
        value = "";
        parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var quoted = false;
        var colon = -1;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"')
                quoted = !quoted;
            else if (line[i] == ':' && !quoted)
            {
                colon = i;
                break;
            }
        }

        if (colon <= 0)
            return false;

        var head = line[..colon].Split(';');
        name = head[0].Trim().ToUpperInvariant();
        for (var i = 1; i < head.Length; i++)
        {
            var equals = head[i].IndexOf('=');
            if (equals > 0)
                parameters[head[i][..equals].Trim()] = head[i][(equals + 1)..].Trim().Trim('"');
        }

        value = line[(colon + 1)..].Trim();
        return true;
    }

    /// <summary>Время события в местном времени компьютера.</summary>
    private static bool ParseTime(string value, string? zone, out DateTime time, out bool dateOnly)
    {
        time = default;
        dateOnly = false;
        value = value.Trim();
        if (value.Length == 8 && DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
        {
            dateOnly = true;
            return true;
        }

        var utc = value.EndsWith('Z');
        var body = utc ? value[..^1] : value;
        if (!DateTime.TryParseExact(body, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return false;

        if (utc)
        {
            time = DateTime.SpecifyKind(parsed, DateTimeKind.Utc).ToLocalTime();
            return true;
        }

        if (!string.IsNullOrWhiteSpace(zone) && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var info))
        {
            try
            {
                time = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified), info).ToLocalTime();
                return true;
            }
            catch (ArgumentException)
            {
                // Время попало в «дыру» перехода на летнее время — берём как местное.
            }
        }

        time = DateTime.SpecifyKind(parsed, DateTimeKind.Local);
        return true;
    }

    private static string Unescape(string value)
    {
        return value.Replace("\\n", " ", StringComparison.OrdinalIgnoreCase).Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\").Trim();
    }

    private static readonly Dictionary<string, DayOfWeek> DayCodes = new()
    {
        ["MO"] = DayOfWeek.Monday,
        ["TU"] = DayOfWeek.Tuesday,
        ["WE"] = DayOfWeek.Wednesday,
        ["TH"] = DayOfWeek.Thursday,
        ["FR"] = DayOfWeek.Friday,
        ["SA"] = DayOfWeek.Saturday,
        ["SU"] = DayOfWeek.Sunday
    };

    private sealed class RawEvent
    {
        public string Uid = "";
        public string Title = "";
        public string Location = "";
        public DateTime? Start;
        public DateTime? End;
        public bool AllDay;
        public DateTime? RecurrenceId;
        public Dictionary<string, string> Rule { get; } = [];
        public HashSet<DateTime> Excluded { get; } = [];
    }
}
