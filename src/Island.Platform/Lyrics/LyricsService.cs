using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Island.Core.Lyrics;
using Island.Platform.Storage;

namespace Island.Platform.Lyrics;

/// <summary>
/// Тексты песен из LRCLIB (lrclib.net) — открытая база, ключ не нужен.
/// Сначала точный запрос по исполнителю, названию и длительности, затем поиск с выбором
/// самой близкой по длине записи. Ответы, включая «не найдено», кэшируются в базе.
/// </summary>
public sealed class LyricsService
{
    private static readonly TimeSpan RetryMissing = TimeSpan.FromDays(3);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly IslandDatabase _database;

    public LyricsService(IslandDatabase database)
    {
        _database = database;
        _http.BaseAddress = new Uri("https://lrclib.net");
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Island/1.0 (Dynamic Island for Windows)");
    }

    public async Task<LyricsDocument> GetAsync(string artist, string title, string album, TimeSpan duration, CancellationToken cancel = default)
    {
        var (cleanArtist, cleanTitle) = TrackCleaner.Normalize(artist, title);
        if (cleanTitle.Length == 0)
            return LyricsDocument.Empty;

        var seconds = (int)Math.Round(duration.TotalSeconds);
        var key = TrackCleaner.Key(cleanArtist, cleanTitle) + "|" + seconds / 4;
        if (ReadCache(key) is { } cached)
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
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            // Сеть недоступна: в кэш не пишем, чтобы спросить снова при следующем запуске трека.
            if (cancel.IsCancellationRequested)
                throw new OperationCanceledException(cancel);
            return LyricsDocument.Empty;
        }

        WriteCache(key, found);
        return found is null ? LyricsDocument.Empty : LrcParser.Parse(found.Synced, found.Plain, found.Instrumental);
    }

    private async Task<Found?> GetExactAsync(string artist, string title, string album, int seconds, CancellationToken cancel)
    {
        var url = $"/api/get?artist_name={Uri.EscapeDataString(artist)}&track_name={Uri.EscapeDataString(title)}";
        if (!string.IsNullOrWhiteSpace(album))
            url += $"&album_name={Uri.EscapeDataString(album)}";
        if (seconds > 0)
            url += $"&duration={seconds.ToString(CultureInfo.InvariantCulture)}";

        using var response = await _http.GetAsync(url, cancel);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
        return Read(document.RootElement);
    }

    private async Task<Found?> SearchAsync(string artist, string title, int seconds, CancellationToken cancel)
    {
        var url = artist.Length > 0
            ? $"/api/search?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}"
            : $"/api/search?q={Uri.EscapeDataString(title)}";

        using var response = await _http.GetAsync(url, cancel);
        if (!response.IsSuccessStatusCode)
            return null;

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return null;

        Found? best = null;
        var bestScore = double.MaxValue;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var candidate = Read(item);
            if (candidate is null)
                continue;

            // Синхронный текст ценнее простого; из равных — ближайший по длительности.
            var score = candidate.Synced is null ? 1000d : 0d;
            if (seconds > 0 && candidate.Duration > 0)
                score += Math.Abs(candidate.Duration - seconds);
            if (seconds > 0 && candidate.Duration > 0 && Math.Abs(candidate.Duration - seconds) > 12)
                score += 500;
            if (score < bestScore)
            {
                best = candidate;
                bestScore = score;
            }
        }

        return best;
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
        return new Found(synced, plain, instrumental, duration);
    }

    private static string? Text(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
    }

    private LyricsDocument? ReadCache(string key)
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

    private void WriteCache(string key, Found? found)
    {
        using var command = _database.Connection.CreateCommand();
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

    private sealed record Found(string? Synced, string? Plain, bool Instrumental, double Duration);
}
