using System.Globalization;
using System.Text.RegularExpressions;

namespace Island.Core.Lyrics;

public readonly record struct LyricLine(TimeSpan Time, string Text);

/// <summary>Текст песни: строки с таймингом либо просто текст без синхронизации.</summary>
public sealed class LyricsDocument
{
    public static readonly LyricsDocument Empty = new([], synced: false, instrumental: false);

    public LyricsDocument(IReadOnlyList<LyricLine> lines, bool synced, bool instrumental)
    {
        Lines = lines;
        Synced = synced;
        Instrumental = instrumental;
    }

    public IReadOnlyList<LyricLine> Lines { get; }

    /// <summary>Истина, если у строк есть время и их можно подсвечивать в такт.</summary>
    public bool Synced { get; }

    public bool Instrumental { get; }

    public bool IsEmpty => Lines.Count == 0;

    /// <summary>Индекс строки, которая звучит в <paramref name="position"/>. −1 — ещё вступление.</summary>
    public int IndexAt(TimeSpan position)
    {
        if (!Synced || Lines.Count == 0)
            return -1;

        var low = 0;
        var high = Lines.Count - 1;
        var found = -1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (Lines[middle].Time <= position)
            {
                found = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return found;
    }
}

/// <summary>Разбор формата LRC: «[мм:сс.сс] строка», несколько меток на строку, тег [offset:].</summary>
public static partial class LrcParser
{
    public static LyricsDocument Parse(string? synced, string? plain = null, bool instrumental = false)
    {
        if (!string.IsNullOrWhiteSpace(synced))
        {
            var lines = ParseSynced(synced);
            if (lines.Count > 0)
                return new LyricsDocument(lines, synced: true, instrumental);
        }

        if (!string.IsNullOrWhiteSpace(plain))
        {
            var lines = plain
                .ReplaceLineEndings("\n")
                .Split('\n')
                .Select(line => new LyricLine(TimeSpan.Zero, line.Trim()))
                .ToList();
            return new LyricsDocument(lines, synced: false, instrumental);
        }

        return new LyricsDocument([], synced: false, instrumental);
    }

    private static List<LyricLine> ParseSynced(string text)
    {
        var result = new List<LyricLine>();
        var offset = TimeSpan.Zero;
        foreach (var raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;

            var offsetMatch = OffsetTag().Match(line);
            if (offsetMatch.Success && int.TryParse(offsetMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
            {
                // По стандарту положительный offset сдвигает текст раньше.
                offset = TimeSpan.FromMilliseconds(-ms);
                continue;
            }

            var stamps = TimeTag().Matches(line);
            if (stamps.Count == 0)
                continue;

            var last = stamps[^1];
            var content = WordTag().Replace(line[(last.Index + last.Length)..], "").Trim();
            foreach (Match stamp in stamps)
            {
                if (!int.TryParse(stamp.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
                    continue;
                var secondsText = stamp.Groups[2].Value.Replace(',', '.').Replace(':', '.');
                if (!double.TryParse(secondsText, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || !double.IsFinite(seconds))
                    continue;

                var time = TimeSpan.FromSeconds(minutes * 60 + seconds) + offset;
                result.Add(new LyricLine(time < TimeSpan.Zero ? TimeSpan.Zero : time, content));
            }
        }

        result.Sort((left, right) => left.Time.CompareTo(right.Time));
        return result;
    }

    [GeneratedRegex(@"\[(\d{1,3}):(\d{1,2}(?:[.,:]\d{1,3})?)\]")]
    private static partial Regex TimeTag();

    [GeneratedRegex(@"<\d{1,3}:\d{1,2}(?:[.,:]\d{1,3})?>")]
    private static partial Regex WordTag();

    [GeneratedRegex(@"^\[offset:\s*([+-]?\d+)\s*\]$", RegexOptions.IgnoreCase)]
    private static partial Regex OffsetTag();
}

/// <summary>
/// Приводит название трека к виду, по которому его находит база текстов:
/// срезает «(Official Video)», «feat. …», «- Topic» и делит «Исполнитель - Песня».
/// </summary>
public static partial class TrackCleaner
{
    public static (string Artist, string Title) Normalize(string? artist, string? title)
    {
        var cleanTitle = CleanTitle(title ?? "");
        var cleanArtist = CleanArtist(artist ?? "");

        // Браузер отдаёт название ролика целиком, а исполнителем — имя канала.
        var split = SplitDash().Match(cleanTitle);
        if (split.Success)
        {
            var left = split.Groups[1].Value.Trim();
            var right = split.Groups[2].Value.Trim();
            if (cleanArtist.Length == 0 || !cleanTitle.Contains(cleanArtist, StringComparison.OrdinalIgnoreCase) || left.Equals(cleanArtist, StringComparison.OrdinalIgnoreCase))
            {
                cleanArtist = CleanArtist(left);
                cleanTitle = CleanTitle(right);
            }
        }

        return (cleanArtist, cleanTitle);
    }

    /// <summary>Ключ кэша: один и тот же трек из разных плееров должен давать одну строку.</summary>
    public static string Key(string artist, string title)
    {
        return (Squash(artist) + "|" + Squash(title)).ToLowerInvariant();
    }

    private static string CleanTitle(string title)
    {
        var value = Brackets().Replace(title, match => IsNoise(match.Value) ? "" : match.Value);
        value = Feat().Replace(value, "");
        value = TrailingNoise().Replace(value, "");
        return Squash(value.Trim(' ', '-', '–', '—', '|', '"', '«', '»'));
    }

    private static string CleanArtist(string artist)
    {
        var value = TopicSuffix().Replace(artist, "");
        value = Vevo().Replace(value, "");
        // «A, B & C» — базе текстов нужен первый исполнитель.
        var comma = value.IndexOfAny([',', ';']);
        if (comma > 0)
            value = value[..comma];
        return Squash(value.Trim());
    }

    private static readonly string[] Noise =
    [
        "official", "video", "audio", "lyric", "visualizer", "remaster", "hd", "hq", "4k", "mv", "explicit",
        "feat", "ft.", "prod", "live", "version", "edit", "клип", "премьера", "официаль", "текст", "альбом"
    ];

    private static bool IsNoise(string bracket)
    {
        var text = bracket.ToLowerInvariant();
        for (var i = 0; i < Noise.Length; i++)
        {
            if (text.Contains(Noise[i], StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static string Squash(string value) => Spaces().Replace(value, " ").Trim();

    [GeneratedRegex(@"\s*[\(\[][^\)\]]*[\)\]]")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"\s+(feat\.?|ft\.?|featuring)\s+.*$", RegexOptions.IgnoreCase)]
    private static partial Regex Feat();

    [GeneratedRegex(@"\s+/\s+.*$|\s*\|.*$")]
    private static partial Regex TrailingNoise();

    [GeneratedRegex(@"^(.{1,80}?)\s+[-–—]\s+(.{1,200})$")]
    private static partial Regex SplitDash();

    [GeneratedRegex(@"\s*-\s*Topic$", RegexOptions.IgnoreCase)]
    private static partial Regex TopicSuffix();

    [GeneratedRegex(@"VEVO$", RegexOptions.IgnoreCase)]
    private static partial Regex Vevo();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();
}
