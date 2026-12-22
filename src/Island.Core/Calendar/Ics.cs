using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Island.Core.Calendar;

/// <param name="Source">Откуда событие: «Календарь», «Windows», «Напоминание».</param>
/// <param name="MeetingUrl">Ссылка на видеозвонок (Zoom, Google Meet, Teams, Телемост и др.), если найдена.</param>
public sealed record CalendarEvent(string Title, DateTime Start, DateTime End, bool AllDay, string Location, string Source, string? MeetingUrl = null);

/// <summary>
/// Разбор календаря в формате iCalendar (.ics): так отдают события Google, Outlook, Яндекс
/// и почти любой другой календарь. Повторяющиеся события раскрываются в отдельные встречи
/// внутри запрошенного окна. Поддержаны правила DAILY, WEEKLY (с BYDAY), MONTHLY и YEARLY
/// с INTERVAL, COUNT и UNTIL; сложные правила вроде «второй вторник месяца» идут как ежемесячные.
/// </summary>
public static partial class Ics
{
    private const int MaxOccurrences = 4000;
    private const double MaxDurationSeconds = 365d * 86400;

    private static readonly ConcurrentDictionary<string, TimeZoneInfo?> TimeZones = new(StringComparer.Ordinal);

    public static List<CalendarEvent> Parse(string text, DateTime from, DateTime to, string source)
    {
        var raw = ReadEvents(text);

        // Перенесённая или отменённая встреча серии приходит отдельным событием с RECURRENCE-ID:
        // исходное время из серии нужно убрать, иначе встреча задвоится или останется отменённой.
        var moved = new HashSet<(string Uid, DateTime Time)>();
        foreach (var item in raw)
        {
            if (item.RecurrenceId is { } original && item.Uid.Length > 0)
                moved.Add((item.Uid, original));
        }

        var result = new List<CalendarEvent>();
        foreach (var item in raw)
        {
            if (item.Cancelled || item.Start is not { } start)
                continue;

            var length = item.End is { } end && end > start
                ? end - start
                : item.Duration is { } duration && duration > TimeSpan.Zero
                    ? duration
                    : item.AllDay ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1);

            var meetingUrl = ExtractMeetingUrl(item.Url, item.Location, item.Description);
            foreach (var occurrence in Occurrences(item, start, from, to, length))
            {
                if (occurrence + length <= from || occurrence > to)
                    continue;
                if (item.Excluded.Contains(occurrence))
                    continue;
                if (item.RecurrenceId is null && moved.Contains((item.Uid, occurrence)))
                    continue;

                result.Add(new CalendarEvent(
                    item.Title.Length > 0 ? item.Title : "Без названия",
                    occurrence,
                    occurrence + length,
                    item.AllDay,
                    item.Location,
                    source,
                    meetingUrl));
            }
        }

        result.Sort((left, right) => left.Start.CompareTo(right.Start));
        return result;
    }

    private static IEnumerable<DateTime> Occurrences(RawEvent item, DateTime start, DateTime windowStart, DateTime windowEnd, TimeSpan length)
    {
        if (item.Rule.Count == 0 || !item.Rule.TryGetValue("FREQ", out var frequency))
        {
            yield return start;
            yield break;
        }

        var interval = item.Rule.TryGetValue("INTERVAL", out var intervalText) && int.TryParse(intervalText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : 1;
        var count = item.Rule.TryGetValue("COUNT", out var countText) && int.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit >= 0 ? limit : int.MaxValue;
        if (count == 0)
            yield break;

        var until = item.Rule.TryGetValue("UNTIL", out var untilText) && ParseTime(untilText, null, out var untilTime, out var untilDateOnly)
            ? untilDateOnly ? untilTime.AddDays(1).AddSeconds(-1) : untilTime
            : DateTime.MaxValue;
        var stop = until < windowEnd ? until : windowEnd;
        if (start > stop)
            yield break;

        var earliest = windowStart > DateTime.MinValue + length ? windowStart - length : DateTime.MinValue;

        var days = new List<DayOfWeek>();
        if (frequency == "WEEKLY" && item.Rule.TryGetValue("BYDAY", out var byDay))
        {
            foreach (var token in byDay.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (token.Length >= 2 && DayCodes.TryGetValue(token[^2..], out var day) && !days.Contains(day))
                    days.Add(day);
            }
        }

        var produced = 0;
        if (days.Count > 0)
        {
            // Неделя считается с понедельника; внутри неё дни идут по порядку.
            var monday = start.Date.AddDays(-(((int)start.DayOfWeek + 6) % 7));
            days.Sort((left, right) => (((int)left + 6) % 7).CompareTo(((int)right + 6) % 7));

            long skipWeeks = 0;
            if (earliest > start)
            {
                var weeksBehind = (long)Math.Floor((earliest.Date - monday).TotalDays / (7.0 * interval));
                skipWeeks = Math.Max(0, weeksBehind - 1);
            }

            if (skipWeeks > 0)
            {
                var firstWeekCount = 0;
                foreach (var day in days)
                {
                    if (monday.AddDays(((int)day + 6) % 7) + start.TimeOfDay >= start)
                        firstWeekCount++;
                }

                var skipped = firstWeekCount + (skipWeeks - 1) * days.Count;
                if (skipped >= count)
                    yield break;

                produced = (int)skipped;
            }

            for (var iter = 0; iter < MaxOccurrences; iter++)
            {
                var offsetDays = 7.0 * interval * (skipWeeks + iter);
                if (offsetDays > (DateTime.MaxValue.Date - monday).TotalDays)
                    yield break;

                var weekStart = monday.AddDays(offsetDays);
                if (weekStart > stop)
                    yield break;

                foreach (var day in days)
                {
                    var dayOffset = ((int)day + 6) % 7;
                    if (dayOffset > (DateTime.MaxValue.Date - weekStart).TotalDays)
                        yield break;

                    var occurrence = weekStart.AddDays(dayOffset) + start.TimeOfDay;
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

        // Перематываем старую серию поближе к началу окна, чтобы события старше 11 лет не пропадали за MaxOccurrences.
        long startStep = 0;
        if (earliest > start)
        {
            switch (frequency)
            {
                case "DAILY":
                {
                    var skip = Math.Max(0L, (long)Math.Floor((earliest - start).TotalDays / interval) - 1);
                    if (skip >= count)
                        yield break;
                    startStep = skip;
                    produced = (int)skip;
                    break;
                }
                case "WEEKLY":
                {
                    var skip = Math.Max(0L, (long)Math.Floor((earliest - start).TotalDays / (7.0 * interval)) - 1);
                    if (skip >= count)
                        yield break;
                    startStep = skip;
                    produced = (int)skip;
                    break;
                }
                case "MONTHLY":
                {
                    var monthsDiff = (earliest.Year - start.Year) * 12 + (earliest.Month - start.Month);
                    var targetSkip = Math.Max(0, monthsDiff / interval - 1);
                    if (count == int.MaxValue || start.Day <= 28)
                    {
                        if (targetSkip >= count)
                            yield break;
                        startStep = targetSkip;
                        produced = targetSkip;
                    }
                    else
                    {
                        for (var s = 0; s < targetSkip; s++)
                        {
                            var totalMonths = (long)(start.Year - 1) * 12 + (start.Month - 1) + (long)interval * s;
                            if (totalMonths > 9999L * 12 - 1)
                                yield break;
                            var y = (int)(totalMonths / 12) + 1;
                            var m = (int)(totalMonths % 12) + 1;
                            if (DateTime.DaysInMonth(y, m) >= start.Day && ++produced >= count)
                                yield break;
                        }
                        startStep = targetSkip;
                    }

                    break;
                }
                case "YEARLY":
                {
                    var yearsDiff = earliest.Year - start.Year;
                    var targetSkip = Math.Max(0, yearsDiff / interval - 1);
                    if (count == int.MaxValue || !(start.Month == 2 && start.Day == 29))
                    {
                        if (targetSkip >= count)
                            yield break;
                        startStep = targetSkip;
                        produced = targetSkip;
                    }
                    else
                    {
                        for (var s = 0; s < targetSkip; s++)
                        {
                            var y = (long)start.Year + (long)interval * s;
                            if (y > 9999)
                                yield break;
                            if (DateTime.IsLeapYear((int)y) && ++produced >= count)
                                yield break;
                        }
                        startStep = targetSkip;
                    }

                    break;
                }
            }
        }

        for (var iter = 0; iter < MaxOccurrences && produced < count; iter++)
        {
            var step = startStep + iter;
            DateTime occurrence;
            switch (frequency)
            {
                case "DAILY":
                {
                    var addDays = (double)interval * step;
                    if (addDays > (DateTime.MaxValue - start).TotalDays)
                        yield break;
                    occurrence = start.AddDays(addDays);
                    break;
                }
                case "WEEKLY":
                {
                    var addDays = 7.0 * interval * step;
                    if (addDays > (DateTime.MaxValue - start).TotalDays)
                        yield break;
                    occurrence = start.AddDays(addDays);
                    break;
                }
                case "MONTHLY":
                {
                    var addMonths = (long)interval * step;
                    var totalMonths = (long)(start.Year - 1) * 12 + (start.Month - 1) + addMonths;
                    if (totalMonths > 9999L * 12 - 1 || addMonths > int.MaxValue)
                        yield break;
                    occurrence = start.AddMonths((int)addMonths);
                    if (occurrence.Day != start.Day)
                        continue; // 31-е число есть не в каждом месяце
                    break;
                }
                case "YEARLY":
                {
                    var addYears = (long)interval * step;
                    if (start.Year + addYears > 9999)
                        yield break;
                    occurrence = start.AddYears((int)addYears);
                    if (occurrence.Day != start.Day)
                        continue; // 29 февраля
                    break;
                }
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
                case "DESCRIPTION":
                    current.Description = Unescape(value);
                    break;
                case "URL":
                    current.Url = Unescape(value);
                    break;
                case "STATUS":
                    if (value.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase))
                        current.Cancelled = true;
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
                case "DURATION":
                    if (TryParseDuration(value, out var duration))
                        current.Duration = duration;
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

    /// <summary>Делит строку «ИМЯ;ПАРАМЕТР=значение:содержимое». Двоеточия и точки с запятой внутри кавычек не считаются.</summary>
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

        var head = line.AsSpan(0, colon);
        quoted = false;
        var partStart = 0;
        var first = true;
        for (var i = 0; i <= head.Length; i++)
        {
            if (i < head.Length)
            {
                if (head[i] == '"')
                {
                    quoted = !quoted;
                    continue;
                }

                if (head[i] != ';' || quoted)
                    continue;
            }

            var segment = head[partStart..i];
            partStart = i + 1;
            if (first)
            {
                name = segment.Trim().ToString().ToUpperInvariant();
                first = false;
                continue;
            }

            var equals = segment.IndexOf('=');
            if (equals > 0)
            {
                var key = segment[..equals].Trim().ToString();
                var paramValue = segment[(equals + 1)..].Trim().Trim('"').ToString();
                parameters[key] = paramValue;
            }
        }

        value = line[(colon + 1)..].Trim();
        return name.Length > 0;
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

        if (!string.IsNullOrWhiteSpace(zone) && ResolveZone(zone) is { } info)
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

    private static TimeZoneInfo? ResolveZone(string id) =>
        TimeZones.GetOrAdd(id, static key => TimeZoneInfo.TryFindSystemTimeZoneById(key, out var info) ? info : null);

    /// <summary>Разбирает ISO 8601 DURATION вида «P1W», «PT1H30M», «P2DT4H».</summary>
    private static bool TryParseDuration(string value, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        var match = IsoDuration().Match(value.Trim());
        if (!match.Success || match.Groups["sign"].Value == "-")
            return false;

        double totalSeconds = 0;
        var hasPart = false;

        bool AddGroup(string name, double scale)
        {
            var group = match.Groups[name];
            if (!group.Success)
                return true;
            hasPart = true;
            if (!double.TryParse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var num))
                return false;
            var added = num * scale;
            if (!double.IsFinite(added) || totalSeconds + added > MaxDurationSeconds)
                return false;
            totalSeconds += added;
            return true;
        }

        if (!AddGroup("w", 7 * 86400)
            || !AddGroup("d", 86400)
            || !AddGroup("h", 3600)
            || !AddGroup("m", 60)
            || !AddGroup("s", 1)
            || !hasPart
            || totalSeconds <= 0)
            return false;

        duration = TimeSpan.FromSeconds(totalSeconds);
        return true;
    }

    /// <summary>Ищет первую ссылку на созвон (Zoom, Meet, Teams, Телемост, Jitsi, Webex, Discord) в полях события.</summary>
    public static string? ExtractMeetingUrl(params string?[] fields)
    {
        foreach (var field in fields)
        {
            if (string.IsNullOrWhiteSpace(field))
                continue;

            var match = MeetingLink().Match(field);
            if (!match.Success)
                continue;

            var candidate = match.Value.TrimEnd('.', ',', ';', ')', '>', ']', '\'', '"');
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                return uri.AbsoluteUri;
        }

        return null;
    }

    private static string Unescape(string value)
    {
        if (!value.Contains('\\'))
            return value.Trim();

        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                var next = value[++i];
                switch (next)
                {
                    case '\\':
                        builder.Append('\\');
                        break;
                    case 'n':
                    case 'N':
                        builder.Append(' ');
                        break;
                    case ',':
                        builder.Append(',');
                        break;
                    case ';':
                        builder.Append(';');
                        break;
                    default:
                        builder.Append('\\').Append(next);
                        break;
                }
            }
            else
            {
                builder.Append(value[i]);
            }
        }

        return builder.ToString().Trim();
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

    [GeneratedRegex(@"^(?<sign>[+-])?P(?:(?<w>\d+)W|(?:(?<d>\d+)D)?(?:T(?:(?<h>\d+)H)?(?:(?<m>\d+)M)?(?:(?<s>\d+)S)?)?)$", RegexOptions.IgnoreCase)]
    private static partial Regex IsoDuration();

    [GeneratedRegex(@"https?://(?:(?:[a-z0-9-]+\.)*zoom\.us/(?:j|w|my)/[^\s<>'""()\[\]]+|meet\.google\.com/[^\s<>'""()\[\]]+|teams\.(?:microsoft|live)\.com/[^\s<>'""()\[\]]+|telemost\.yandex\.(?:ru|com)/[^\s<>'""()\[\]]+|meet\.jit\.si/[^\s<>'""()\[\]]+|(?:[a-z0-9-]+\.)+webex\.com/[^\s<>'""()\[\]]+|discord\.gg/[^\s<>'""()\[\]]+|discord\.com/channels/[^\s<>'""()\[\]]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MeetingLink();

    private sealed class RawEvent
    {
        public string Uid = "";
        public string Title = "";
        public string Location = "";
        public string Description = "";
        public string Url = "";
        public bool Cancelled;
        public DateTime? Start;
        public DateTime? End;
        public TimeSpan? Duration;
        public bool AllDay;
        public DateTime? RecurrenceId;
        public Dictionary<string, string> Rule { get; } = [];
        public HashSet<DateTime> Excluded { get; } = [];
    }
}
