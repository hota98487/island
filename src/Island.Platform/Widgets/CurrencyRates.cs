using System.Net.Http;
using System.Text.Json;
using Island.Platform.Network;
using Island.Platform.Storage;

namespace Island.Platform.Widgets;

/// <summary>
/// Курсы валют для пересчёта в командной строке («100 usd в rub»). Таблица берётся целиком
/// с open.er-api.com (без ключа, обновляется раз в сутки), живёт в памяти шесть часов и
/// сохраняется в базе: без сети считаем по последним известным курсам.
/// </summary>
public sealed class CurrencyRates
{
    private const string CacheKey = "currency.rates";
    private const int MaxResponseBytes = 256 * 1024;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryPause = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    private readonly KeyValueStore? _store;
    private bool _restored;
    private readonly object _gate = new();
    private Dictionary<string, double> _rates = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _fetched;
    private DateTime _failed;
    private Task<bool>? _loading;

    public CurrencyRates(KeyValueStore? store = null)
    {
        // Сохранённые курсы читаются из базы при первом обращении, а не при запуске острова.
        _store = store;
    }

    /// <summary>Когда получены курсы, по которым идёт пересчёт. null — курсов ещё нет.</summary>
    public DateTime? Updated
    {
        get
        {
            lock (_gate)
            {
                Restore();
                return _rates.Count == 0 ? null : _fetched;
            }
        }
    }

    /// <summary>Курсы есть и ещё свежие — в сеть идти незачем.</summary>
    public bool IsFresh
    {
        get
        {
            lock (_gate)
            {
                Restore();
                return _rates.Count > 0 && DateTime.UtcNow - _fetched < Lifetime;
            }
        }
    }

    /// <summary>Пересчёт по курсам, которые уже в памяти. Ложь — курса для одной из валют нет.</summary>
    public bool TryConvert(double amount, string from, string to, out double result)
    {
        lock (_gate)
        {
            Restore();
            if (_rates.TryGetValue(from, out var source) && _rates.TryGetValue(to, out var target) && source > 0)
            {
                result = amount / source * target;
                return true;
            }
        }

        result = double.NaN;
        return false;
    }

    /// <summary>Загружает курсы, если они устарели. Истина — после вызова курсы в памяти есть (пусть и старые).</summary>
    public Task<bool> EnsureAsync()
    {
        lock (_gate)
        {
            Restore();
            if (_rates.Count > 0 && DateTime.UtcNow - _fetched < Lifetime)
                return Task.FromResult(true);

            // После неудачи полминуты не стучимся в сеть на каждую набранную букву.
            if (DateTime.UtcNow - _failed < RetryPause)
                return Task.FromResult(_rates.Count > 0);

            var task = _loading ??= LoadAsync();
            if (task.IsCompleted)
                _loading = null;
            return task;
        }
    }

    private async Task<bool> LoadAsync()
    {
        try
        {
            var json = await PlatformHttp.GetStringLimitedAsync("https://open.er-api.com/v6/latest/USD", MaxResponseBytes, RequestTimeout, allowHttp: false);
            var rates = Parse(json);
            if (rates.Count == 0)
                throw new JsonException("В ответе нет курсов.");

            var now = DateTime.UtcNow;
            lock (_gate)
            {
                _rates = rates;
                _fetched = now;
            }

            try
            {
                // KeyValueStore сам синхронизирует доступ к SQLite через IslandDatabase.SyncRoot.
                _store?.Set(CacheKey, JsonSerializer.Serialize(new Saved(now, rates)));
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException or InvalidOperationException)
            {
                // Кэш не записался — курсы всё равно в памяти.
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or FormatException)
        {
            lock (_gate)
            {
                _failed = DateTime.UtcNow;
                return _rates.Count > 0;
            }
        }
        finally
        {
            lock (_gate)
                _loading = null;
        }
    }

    /// <summary>Разбирает ответ сервиса: {"result":"success","rates":{"USD":1,"EUR":0.92,…}}.</summary>
    public static Dictionary<string, double> Parse(string json)
    {
        var rates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("rates", out var node) || node.ValueKind != JsonValueKind.Object)
            return rates;

        foreach (var pair in node.EnumerateObject())
        {
            if (pair.Value.ValueKind == JsonValueKind.Number && pair.Value.TryGetDouble(out var rate) && rate > 0 && double.IsFinite(rate))
                rates[pair.Name] = rate;
        }

        return rates;
    }

    private void Restore()
    {
        if (_restored)
            return;

        _restored = true;
        try
        {
            // KeyValueStore синхронизирует чтение через IslandDatabase.SyncRoot.
            if (_store?.Get(CacheKey) is not { } json || JsonSerializer.Deserialize<Saved>(json) is not { Rates.Count: > 0 } saved)
                return;

            _rates = new Dictionary<string, double>(saved.Rates, StringComparer.OrdinalIgnoreCase);
            _fetched = saved.Time;
        }
        catch (Exception ex) when (ex is JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
        }
    }

    private sealed record Saved(DateTime Time, Dictionary<string, double> Rates);
}
