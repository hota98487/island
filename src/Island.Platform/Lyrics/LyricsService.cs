using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Island.Core.Lyrics;
using Island.Platform.Network;
using Island.Platform.Storage;

namespace Island.Platform.Lyrics;

/// <summary>
/// Тексты песен из LRCLIB (lrclib.net) — открытая база, ключ не нужен.
/// Сначала точный запрос по исполнителю, названию и длительности, затем поиск с проверкой
/// совпадения названия/исполнителя и выбором ближайшей по длине записи.
/// Чтение и запись кэша SQLite выполняются в фоне под блокировкой базы.
/// </summary>
public sealed class LyricsService
{
    private const string ApiRoot = "https://lrclib.net";
    private const int MaxResponseBytes = 512 * 1024;
    private const int MaxCacheRows = 500;
    private static readonly TimeSpan RetryMissing = TimeSpan.FromDays(3);
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(10);

    private readonly IslandDatabase _database;

    public LyricsService(IslandDatabase database)
    {
        _database = database;
    }

    public async Task<LyricsDocument> GetAsync(string artist, string title, string album, TimeSpan duration, CancellationToken cancel = default)
    {
        var (cleanArtist, cleanTitle) = TrackCleaner.Normalize(artist, title);
        if (cleanTitle.Length == 0)
            return LyricsDocument.Empty;

        var seconds = (int)Math.Round(duration.TotalSeconds);
        var key = TrackCleaner.Key(cleanArtist, cleanTitle) + "|" + seconds / 4;
        if (await Task.Run(() => ReadCache(key), cancel) is { } cached)
            return cached;

        Found? found = null;
        try
        {
            if (cleanArtist.Length > 0)
                found = await GetExactAsync(cleanArtist, cleanTitle, album, seconds, cancel);
            found ??= await SearchAsync(cleanArtist, cleanTitle, seconds, cancel);

            // Чистка могла срезать лишнее — пробуем ещё раз с названием как есть.
            if (found is null && !string.Equals(cleanTitle, title.Trim(), StringComparison.OrdinalIgnoreCase))
                found = await SearchAsync(artist.Trim(), title.Trim(), seconds, cancel);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            // Сеть недоступна: в кэш не пишем, чтобы спросить снова при следующем запуске трека.
            return LyricsDocument.Empty;
        }

        // Промах при неизвестной длительности (duration <= 0) на 3 дня не кэшируем:
        // плеер часто отдаёт метаданные с длительностью чуть позже старта трека.
        if (found is not null || seconds > 0)
            await Task.Run(() => WriteCache(key, found), cancel);

        return found is null ? LyricsDocument.Empty : LrcParser.Parse(found.Synced, found.Plain, found.Instrumental);
    }

    private static async Task<Found?> GetExactAsync(string artist, string title, string album, int seconds, CancellationToken cancel)
    {
        var url = $"{ApiRoot}/api/get?artist_name={Uri.EscapeDataString(artist)}&track_name={Uri.EscapeDataString(title)}";
        if (!string.IsNullOrWhiteSpace(album))
            url += $"&album_name={Uri.EscapeDataString(album)}";
        if (seconds > 0)
            url += $"&duration={seconds.ToString(CultureInfo.InvariantCulture)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var (status, body) = await PlatformHttp.SendStatusLimitedAsync(request, MaxResponseBytes, NetworkTimeout, cancel, allowHttp: false);
        if (status == HttpStatusCode.NotFound)
            return null;
        if ((int)status is < 200 or >= 300 || body.Length == 0)
            throw new HttpRequestException($"LRCLIB ответил кодом {(int)status}.");

        using var document = JsonDocument.Parse(body);
        return Read(document.RootElement);
    }

    private static async Task<Found?> SearchAsync(string artist, string title, int seconds, CancellationToken cancel)
    {
        var url = artist.Length > 0
            ? $"{ApiRoot}/api/search?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}"
            : $"{ApiRoot}/api/search?q={Uri.EscapeDataString(title)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var (status, body) = await PlatformHttp.SendStatusLimitedAsync(request, MaxResponseBytes, NetworkTimeout, cancel, allowHttp: false);
        if ((int)status is < 200 or >= 300 || body.Length == 0)
            return null;

        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return null;

        Found? best = null;
        var bestScore = double.MaxValue;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var candidate = Read(item);
            if (candidate is null)
                continue;

            // Отсеиваем явно посторонние треки из выдачи поиска.
            var (candArtist, candTitle) = TrackCleaner.Normalize(candidate.Artist, candidate.Title);
            if (!MatchesLoose(title, candidate.Title) && !MatchesLoose(title, candTitle))
                continue;

            var artistMatched = artist.Length == 0
                || MatchesLoose(artist, candidate.Artist)
                || MatchesLoose(artist, candArtist);
            var durationDiff = seconds > 0 && candidate.Duration > 0 ? Math.Abs(candidate.Duration - seconds) : 0;
            if (!artistMatched && seconds > 0 && durationDiff > 15)
                continue;

            // Синхронный текст ценнее простого; из равных — совпавший исполнитель и ближайший по длительности.
            var score = candidate.Synced is null ? 1000d : 0d;
            if (!artistMatched)
                score += 800d;
            score += durationDiff;
            if (durationDiff > 12)
                score += 500d;

            if (score < bestScore)
            {
                best = candidate;
                bestScore = score;
            }
        }

        return best;
    }

    private static bool MatchesLoose(string wanted, string actual)
    {
        if (string.IsNullOrWhiteSpace(wanted) || string.IsNullOrWhiteSpace(actual))
            return false;

        var left = wanted.Trim();
        var right = actual.Trim();
        if (right.Contains(left, StringComparison.OrdinalIgnoreCase)
            || left.Contains(right, StringComparison.OrdinalIgnoreCase))
            return true;

        var wantedWords = SplitWords(left);
        if (wantedWords.Count == 0)
            return false;

        var actualWords = SplitWords(right);
        if (actualWords.Count == 0)
            return false;

        var hits = 0;
        foreach (var word in wantedWords)
        {
            if (actualWords.Contains(word))
                hits++;
        }

        return hits * 2 >= wantedWords.Count;
    }

    private static HashSet<string> SplitWords(string text)
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var isWord = i < text.Length && char.IsLetterOrDigit(text[i]);
            if (isWord)
            {
                if (start < 0)
                    start = i;
            }
            else if (start >= 0)
            {
                var length = i - start;
                if (length >= 2)
                    words.Add(text.Substring(start, length));
                start = -1;
            }
        }

        return words;
    }

    private static Found? Read(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;

        var synced = Text(element, "syncedLyrics");
        var plain = Text(element, "plainLyrics");
        var instrumental = element.TryGetProperty("instrumental", out var flag) && flag.ValueKind == JsonValueKind.True;
        if (synced is null && plain is null && !instrumental)
            return null;

        var duration = element.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
        var artist = Text(element, "artistName") ?? "";
        var title = Text(element, "trackName") ?? "";
        return new Found(synced, plain, instrumental, duration, artist, title);
    }

    private static string? Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return null;

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private LyricsDocument? ReadCache(string key)
    {
        lock (_database.SyncRoot)
        {
            using var command = _database.Connection.CreateCommand();
            command.CommandText = "SELECT synced, plain, instrumental, found, fetched FROM lyrics WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return null;

            var fetched = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4));
            if (reader.GetInt64(3) == 0)
                return DateTimeOffset.UtcNow - fetched < RetryMissing ? LyricsDocument.Empty : null;

            return LrcParser.Parse(
                reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetInt64(2) == 1);
        }
    }

    private void WriteCache(string key, Found? found)
    {
        lock (_database.SyncRoot)
        {
            using var tx = _database.Connection.BeginTransaction();
            using (var command = _database.Connection.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText =
                    """
                    INSERT INTO lyrics (key, synced, plain, instrumental, found, fetched)
                    VALUES ($key, $synced, $plain, $instrumental, $found, $fetched)
                    ON CONFLICT(key) DO UPDATE SET synced = excluded.synced, plain = excluded.plain,
                      instrumental = excluded.instrumental, found = excluded.found, fetched = excluded.fetched
                    """;
                command.Parameters.AddWithValue("$key", key);
                command.Parameters.AddWithValue("$synced", (object?)found?.Synced ?? DBNull.Value);
                command.Parameters.AddWithValue("$plain", (object?)found?.Plain ?? DBNull.Value);
                command.Parameters.AddWithValue("$instrumental", found?.Instrumental == true ? 1 : 0);
                command.Parameters.AddWithValue("$found", found is null ? 0 : 1);
                command.Parameters.AddWithValue("$fetched", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                command.ExecuteNonQuery();
            }

            using (var prune = _database.Connection.CreateCommand())
            {
                prune.Transaction = tx;
                prune.CommandText = "DELETE FROM lyrics WHERE key NOT IN (SELECT key FROM lyrics ORDER BY fetched DESC LIMIT $max)";
                prune.Parameters.AddWithValue("$max", MaxCacheRows);
                prune.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    private sealed record Found(string? Synced, string? Plain, bool Instrumental, double Duration, string Artist, string Title);
}
