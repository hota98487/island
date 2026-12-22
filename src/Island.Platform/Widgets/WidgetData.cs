using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Island.Platform.Network;

namespace Island.Platform.Widgets;

/// <param name="Value">Крупная строка виджета.</param>
/// <param name="Detail">Подпись под ней.</param>
/// <param name="Good">Истина — рост, ложь — падение, null — без окраски.</param>
public sealed record WidgetValue(string Value, string Detail, bool? Good = null);

/// <summary>
/// Сетевые данные для виджетов: курс криптовалют (CoinGecko, без ключа) и произвольное число
/// или строка из внешнего HTTPS-адреса, который отдаёт JSON (с защитой от SSRF и лимитом 256 КБ).
/// Ответы кэшируются на минуту, а одновременные запросы по одному ключу объединяются.
/// </summary>
public sealed class WidgetData
{
    private const int MaxCacheEntries = 64;
    private const int MaxJsonBytes = 262_144;
    private const int MaxCryptoBytes = 65_536;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly Dictionary<string, (DateTime Time, WidgetValue? Value)> _cache = [];
    private readonly Dictionary<string, Task<WidgetValue?>> _inflight = [];

    /// <param name="coin">Идентификатор монеты CoinGecko: bitcoin, ethereum, toncoin…</param>
    public Task<WidgetValue?> CryptoAsync(string coin, CancellationToken cancel = default)
    {
        coin = (coin ?? "").Trim().ToLowerInvariant();
        if (coin.Length == 0)
            return Task.FromResult<WidgetValue?>(null);

        return CachedAsync("crypto:" + coin, async () =>
        {
            var url = $"https://api.coingecko.com/api/v3/simple/price?ids={Uri.EscapeDataString(coin)}&vs_currencies=usd&include_24hr_change=true";
            var json = await PlatformHttp.GetStringLimitedAsync(url, MaxCryptoBytes, RequestTimeout, allowHttp: false);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty(coin, out var node) || !node.TryGetProperty("usd", out var priceNode))
                return null;

            var price = priceNode.GetDouble();
            var change = node.TryGetProperty("usd_24h_change", out var changeNode) && changeNode.ValueKind == JsonValueKind.Number ? changeNode.GetDouble() : (double?)null;
            var text = price >= 100 ? price.ToString("#,0", CultureInfo.GetCultureInfo("ru-RU")) : price.ToString("0.####", CultureInfo.InvariantCulture);
            string detail = "";
            bool? good = null;
            if (change is { } delta)
            {
                var rounded = Math.Round(delta, 1);
                if (rounded == 0)
                    rounded = 0; // нормализуем отрицательный ноль
                var deltaText = rounded > 0 ? "+" + rounded.ToString("0.0") : rounded.ToString("0.0");
                detail = $"{deltaText}% за сутки";
                good = rounded == 0 ? null : rounded > 0;
            }

            return new WidgetValue("$" + text, detail, good);
        }, cancel);
    }

    /// <summary>Берёт значение из внешнего HTTPS JSON по пути вида «data.items.0.price» (без доступа к LAN/localhost).</summary>
    public Task<WidgetValue?> JsonAsync(string url, string path, CancellationToken cancel = default)
    {
        url = (url ?? "").Trim();
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult<WidgetValue?>(null);

        return CachedAsync("json:" + url + "|" + path, async () =>
        {
            var json = await PlatformHttp.GetStringLimitedAsync(
                url,
                MaxJsonBytes,
                RequestTimeout,
                allowHttp: false,
                blockPrivateIp: true);
            using var document = JsonDocument.Parse(json);
            var node = document.RootElement;
            foreach (var part in (path ?? "").Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (node.ValueKind == JsonValueKind.Array && int.TryParse(part, out var index) && index >= 0 && index < node.GetArrayLength())
                    node = node[index];
                else if (node.ValueKind == JsonValueKind.Object && node.TryGetProperty(part, out var child))
                    node = child;
                else
                    return null;
            }

            var text = node.ValueKind switch
            {
                JsonValueKind.String => node.GetString() ?? "",
                JsonValueKind.Number => node.GetDouble().ToString("0.####", CultureInfo.InvariantCulture),
                JsonValueKind.True => "да",
                JsonValueKind.False => "нет",
                _ => node.GetRawText()
            };
            return new WidgetValue(text.Length > 40 ? text[..40] + "…" : text, "");
        }, cancel);
    }

    private async Task<WidgetValue?> CachedAsync(string key, Func<Task<WidgetValue?>> load, CancellationToken cancel)
    {
        Task<WidgetValue?> sharedTask;
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.Time < Lifetime)
                return cached.Value;

            if (!_inflight.TryGetValue(key, out var existing))
            {
                existing = FetchAndStoreAsync(key, load);
                _inflight[key] = existing;
            }

            sharedTask = existing;
        }

        return cancel.CanBeCanceled ? await sharedTask.WaitAsync(cancel) : await sharedTask;
    }

    private async Task<WidgetValue?> FetchAndStoreAsync(string key, Func<Task<WidgetValue?>> load)
    {
        WidgetValue? value;
        try
        {
            value = await load();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or UriFormatException or FormatException)
        {
            value = null;
        }
        finally
        {
            lock (_cache)
                _inflight.Remove(key);
        }

        lock (_cache)
        {
            var now = DateTime.UtcNow;
            if (!_cache.ContainsKey(key) && _cache.Count >= MaxCacheEntries)
                EvictUnlocked(now);
            // Неудачу тоже помним минуту: иначе виджет без сети стучался бы в сервис каждую секунду.
            _cache[key] = (now, value);
        }

        return value;
    }

    private void EvictUnlocked(DateTime now)
    {
        List<string>? expired = null;
        foreach (var (k, entry) in _cache)
        {
            if (now - entry.Time >= Lifetime)
            {
                expired ??= [];
                expired.Add(k);
            }
        }

        if (expired is not null)
        {
            foreach (var k in expired)
                _cache.Remove(k);
        }

        while (_cache.Count >= MaxCacheEntries)
        {
            string? oldestKey = null;
            var oldestTime = DateTime.MaxValue;
            foreach (var (k, entry) in _cache)
            {
                if (entry.Time < oldestTime)
                {
                    oldestTime = entry.Time;
                    oldestKey = k;
                }
            }

            if (oldestKey is null)
                break;
            _cache.Remove(oldestKey);
        }
    }
}
