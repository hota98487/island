using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using Island.Core.Activities;
using Microsoft.Win32;
using ActivityKind = Island.Core.Activities.ActivityKind;

namespace Island.Platform.Downloads;

/// <summary>
/// Источник события, которое узнаётся медленным опросом (диск, сеть). Сам опрос идёт в фоновом
/// потоке не чаще заданного интервала, а результат возвращается в поток интерфейса — как того
/// требует <see cref="IActivitySource"/>.
/// </summary>
public abstract class PolledActivity : IActivitySource
{
    private readonly TimeSpan _interval;
    private long _lastTicks;
    private int _busy;

    protected PolledActivity(TimeSpan interval) => _interval = interval;

    public abstract string Id { get; }

    public ActivityModel? Current { get; private set; }

    public event EventHandler? Changed;

    /// <summary>Вызывается из потока интерфейса раз в секунду-две.</summary>
    public void Poll()
    {
        var now = Environment.TickCount64;
        if (now - _lastTicks < _interval.TotalMilliseconds || Interlocked.Exchange(ref _busy, 1) == 1)
            return;

        _lastTicks = now;
        var context = SynchronizationContext.Current;
        Task.Run(async () =>
        {
            ActivityModel? next = null;
            try
            {
                next = await ScanAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }

            void Apply()
            {
                if (Current?.Title == next?.Title && Current?.Subtitle == next?.Subtitle)
                    return;

                Current = next;
                Changed?.Invoke(this, EventArgs.Empty);
            }

            if (context is null)
                Apply();
            else
                context.Post(_ => Apply(), null);
        });
    }

    protected abstract Task<ActivityModel?> ScanAsync();

    protected static bool IsRunning(string processName)
    {
        var processes = Process.GetProcessesByName(processName);
        foreach (var process in processes)
            process.Dispose();
        return processes.Length > 0;
    }
}

/// <summary>
/// Загрузки и обновления игр в Steam. Клиент записывает ход загрузки в файлы
/// steamapps\appmanifest_*.acf — оттуда берутся название, объём и скачанное.
/// </summary>
public sealed partial class SteamWatcher : PolledActivity
{
    private readonly Dictionary<string, (long Done, long Seen)> _progress = [];

    public SteamWatcher() : base(TimeSpan.FromSeconds(4))
    {
    }

    public override string Id => "steam";

    protected override Task<ActivityModel?> ScanAsync()
    {
        if (!IsRunning("steam"))
            return Task.FromResult<ActivityModel?>(null);

        ActivityModel? best = null;
        long bestSeen = 0;
        var now = Environment.TickCount64;
        foreach (var library in Libraries())
        {
            var apps = Path.Combine(library, "steamapps");
            if (!Directory.Exists(apps))
                continue;

            foreach (var manifest in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                string text;
                try
                {
                    text = File.ReadAllText(manifest);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                var total = Number(text, "BytesToDownload");
                var done = Number(text, "BytesDownloaded");
                if (total <= 0 || done >= total)
                {
                    _progress.Remove(manifest);
                    continue;
                }

                // Поставленная на паузу загрузка выглядит в файле так же, как идущая.
                // Идущей считаем ту, у которой объём менялся в последние две минуты.
                var changed = !_progress.TryGetValue(manifest, out var before) || before.Done != done;
                var seen = changed ? now : before.Seen;
                if (!_progress.ContainsKey(manifest) && DateTime.UtcNow - File.GetLastWriteTimeUtc(manifest) > TimeSpan.FromMinutes(2))
                    seen = 0;
                _progress[manifest] = (done, seen);
                if (seen == 0 || now - seen > 120_000 || seen < bestSeen)
                    continue;

                bestSeen = seen;
                var fraction = done / (double)total;
                var name = Value().Match(text) is { Success: true } match ? match.Groups[1].Value : "Игра";
                best = new ActivityModel
                {
                    Id = Id,
                    Kind = ActivityKind.Download,
                    Title = name,
                    Subtitle = $"Steam · {fraction:P0}",
                    Progress = fraction,
                    Priority = 58,
                    IsActive = true
                };
            }
        }

        return Task.FromResult(best);
    }

    private static IEnumerable<string> Libraries()
    {
        string? root;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            root = key?.GetValue("SteamPath") as string;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            root = null;
        }

        if (string.IsNullOrWhiteSpace(root))
            yield break;

        root = Path.GetFullPath(root);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
        yield return root;

        var index = Path.Combine(root, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(index))
            yield break;

        string text;
        try
        {
            text = File.ReadAllText(index);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (Match match in LibraryPath().Matches(text))
        {
            var path = match.Groups[1].Value.Replace(@"\\", @"\");
            if (seen.Add(path))
                yield return path;
        }
    }

    private static long Number(string text, string key)
    {
        var match = Regex.Match(text, "\"" + key + "\"\\s+\"(\\d+)\"");
        return match.Success && long.TryParse(match.Groups[1].Value, out var value) ? value : 0;
    }

    [GeneratedRegex("\"name\"\\s+\"([^\"]+)\"")]
    private static partial Regex Value();

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"")]
    private static partial Regex LibraryPath();
}

/// <summary>
/// Торренты из qBittorrent через его веб-интерфейс. Работает, если в настройках qBittorrent
/// включён веб-интерфейс и разрешён вход без пароля с этого компьютера
/// (Настройки → Веб-интерфейс → «Пропускать аутентификацию для localhost»).
/// </summary>
public sealed class TorrentWatcher : PolledActivity
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private long _retryAfter;

    public TorrentWatcher() : base(TimeSpan.FromSeconds(4))
    {
    }

    /// <summary>Адрес веб-интерфейса, например http://localhost:8080. Пусто — источник выключен.</summary>
    public string Address { get; set; } = "http://localhost:8080";

    public override string Id => "torrents";

    protected override async Task<ActivityModel?> ScanAsync()
    {
        var address = Address.Trim().TrimEnd('/');
        if (address.Length == 0 || Environment.TickCount64 < _retryAfter || !IsRunning("qbittorrent"))
            return null;

        try
        {
            using var response = await _http.GetAsync(address + "/api/v2/torrents/info?filter=downloading");
            if (!response.IsSuccessStatusCode)
            {
                // Нужен пароль или веб-интерфейс выключен — не стучимся каждые четыре секунды.
                _retryAfter = Environment.TickCount64 + 120_000;
                return null;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            string? name = null;
            double progress = 0, speed = -1;
            var count = 0;
            foreach (var item in document.RootElement.EnumerateArray())
            {
                var state = item.TryGetProperty("state", out var stateNode) ? stateNode.GetString() ?? "" : "";
                if (state.StartsWith("paused", StringComparison.OrdinalIgnoreCase) || state.StartsWith("stopped", StringComparison.OrdinalIgnoreCase))
                    continue;

                count++;
                var itemSpeed = item.TryGetProperty("dlspeed", out var speedNode) && speedNode.TryGetDouble(out var bytes) ? bytes : 0;
                if (itemSpeed <= speed)
                    continue;

                speed = itemSpeed;
                name = item.TryGetProperty("name", out var nameNode) ? nameNode.GetString() : null;
                progress = item.TryGetProperty("progress", out var progressNode) && progressNode.TryGetDouble(out var fraction) ? fraction : 0;
            }

            if (count == 0 || name is null)
                return null;

            var megabytes = Math.Max(0, speed) / (1024d * 1024d);
            return new ActivityModel
            {
                Id = Id,
                Kind = ActivityKind.Download,
                Title = count > 1 ? $"{name} (+{count - 1})" : name,
                Subtitle = megabytes >= 0.1 ? $"{progress:P0} · {megabytes:0.0} МБ/с" : $"{progress:P0}",
                Progress = progress,
                Priority = 57,
                IsActive = true
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or UriFormatException)
        {
            _retryAfter = Environment.TickCount64 + 60_000;
            return null;
        }
    }
}
