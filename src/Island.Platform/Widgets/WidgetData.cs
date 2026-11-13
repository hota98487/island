using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace Island.Platform.Widgets;

/// <param name="Value">Крупная строка виджета.</param>
/// <param name="Detail">Подпись под ней.</param>
/// <param name="Good">Истина — рост, ложь — падение, null — без окраски.</param>
public sealed record WidgetValue(string Value, string Detail, bool? Good = null);

/// <summary>
/// Сетевые данные для виджетов: курс криптовалют (CoinGecko, без ключа) и произвольное число
/// или строка из любого адреса, который отдаёт JSON. Ответы кэшируются на минуту,
/// чтобы виджеты не упирались в ограничения бесплатных сервисов.
/// </summary>
public sealed class WidgetData
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly Dictionary<string, (DateTime Time, WidgetValue? Value)> _cache = [];

    public WidgetData()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Island-Widgets/1.0");
    }

    /// <param name="coin">Идентификатор монеты CoinGecko: bitcoin, ethereum, toncoin…</param>
    public Task<WidgetValue?> CryptoAsync(string coin)
    {
        coin = coin.Trim().ToLowerInvariant();
        return CachedAsync("crypto:" + coin, async () =>
        {
            var url = $"https://api.coingecko.com/api/v3/simple/price?ids={Uri.EscapeDataString(coin)}&vs_currencies=usd&include_24hr_change=true";
            using var document = JsonDocument.Parse(await _http.GetStringAsync(url));
            if (!document.RootElement.TryGetProperty(coin, out var node) || !node.TryGetProperty("usd", out var priceNode))
                return null;

            var price = priceNode.GetDouble();
            var change = node.TryGetProperty("usd_24h_change", out var changeNode) && changeNode.ValueKind == JsonValueKind.Number ? changeNode.GetDouble() : (double?)null;
            var text = price >= 100 ? price.ToString("#,0", CultureInfo.GetCultureInfo("ru-RU")) : price.ToString("0.####", CultureInfo.InvariantCulture);
            return new WidgetValue("$" + text, change is { } delta ? $"{delta:+0.0;-0.0}% за сутки" : "", change is { } sign ? sign >= 0 : null);
        });
    }

    /// <summary>Берёт значение из JSON по пути вида «data.items.0.price».</summary>
    public Task<WidgetValue?> JsonAsync(string url, string path)
    {
        return CachedAsync("json:" + url + "|" + path, async () =>
        {
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                return null;

            using var document = JsonDocument.Parse(await _http.GetStringAsync(url));
            var node = document.RootElement;
            foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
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
        });
    }

    private async Task<WidgetValue?> CachedAsync(string key, Func<Task<WidgetValue?>> load)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.Time < Lifetime)
                return cached.Value;
        }

        WidgetValue? value;
        try
        {
            value = await load();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or UriFormatException or FormatException)
        {
            value = null;
        }

        lock (_cache)
        {
            // Неудачу тоже помним минуту: иначе виджет без сети стучался бы в сервис каждую секунду.
            _cache[key] = (DateTime.UtcNow, value);
        }

        return value;
    }
}
