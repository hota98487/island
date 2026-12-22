using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using Island.Core.Activities;
using Island.Platform.Network;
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

    protected virtual bool ShouldPoll => true;

    /// <summary>Вызывается из потока интерфейса раз в секунду-две.</summary>
    public void Poll()
    {
        if (!ShouldPoll)
        {
            if (Current is not null)
            {
                Current = null;
                Changed?.Invoke(this, EventArgs.Empty);
            }

            return;
        }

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
                next = await ScanAsync().ConfigureAwait(false);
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

    /// <summary>Сколько миллисекунд ответ «запущена ли программа» считается свежим.</summary>
    private const long RunningCacheMs = 15_000;

    private static readonly Dictionary<string, (long At, bool Running)> RunningCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Запущена ли программа. Снимок всех процессов системы стоит дорого, а ответ меняется редко,
    /// поэтому он запоминается на четверть минуты: запущенный Steam или qBittorrent никуда не денется.
    /// </summary>
    protected static bool IsRunning(string processName)
    {
        var now = Environment.TickCount64;
        lock (RunningCache)
        {
            if (RunningCache.TryGetValue(processName, out var cached) && now - cached.At < RunningCacheMs)
                return cached.Running;
        }

        var processes = Process.GetProcessesByName(processName);
        foreach (var process in processes)
            process.Dispose();

        var running = processes.Length > 0;
        lock (RunningCache)
            RunningCache[processName] = (now, running);

        return running;
    }
}

/// <summary>
/// Загрузки и обновления игр в Steam. Изменения файлов <c>steamapps\appmanifest_*.acf</c>
/// отслеживаются через <see cref="FileSystemWatcher"/> и кеш времени изменения (mtime),
/// поэтому сотни неизменившихся манифестов не перечитываются повторно.
/// </summary>
public sealed partial class SteamWatcher : PolledActivity, IDisposable
{
    private readonly Dictionary<string, ManifestCache> _manifests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _watcherLock = new();
    private List<string> _libraries = [];
    private long _librariesScannedAt;
    private int _dirty = 1;
    private bool _disposed;

    public SteamWatcher() : base(TimeSpan.FromSeconds(4))
    {
    }

    public override string Id => "steam";

    protected override Task<ActivityModel?> ScanAsync()
    {
        if (!IsRunning("steam"))
        {
            _manifests.Clear();
            return Task.FromResult<ActivityModel?>(null);
        }

        var now = Environment.TickCount64;
        EnsureLibrariesAndWatchers(now);

        // Если FileSystemWatcher не зафиксировал изменений и активных загрузок нет, не обходим каталог.
        if (Interlocked.Exchange(ref _dirty, 0) == 0 && Current is null && _watchers.Count > 0 && _manifests.Count > 0)
            return Task.FromResult<ActivityModel?>(null);

        ActivityModel? best = null;
        long bestSeen = 0;
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var library in _libraries)
        {
            var apps = Path.Combine(library, "steamapps");
            if (!Directory.Exists(apps))
                continue;

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(apps, "appmanifest_*.acf");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var manifest in files)
            {
                seenFiles.Add(manifest);

                DateTime mtime;
                try
                {
                    mtime = File.GetLastWriteTimeUtc(manifest);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if (!_manifests.TryGetValue(manifest, out var cached) || cached.Mtime != mtime)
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

                    var total = ParseLong(BytesToDownloadRegex().Match(text));
                    var done = ParseLong(BytesDownloadedRegex().Match(text));
                    var name = Value().Match(text) is { Success: true } match ? match.Groups[1].Value : "Игра";

                    long seen;
                    if (total <= 0 || done >= total)
                    {
                        seen = 0;
                    }
                    else
                    {
                        var progressed = cached is null || cached.Done != done;
                        seen = progressed ? now : cached!.Seen;
                        if (cached is null && DateTime.UtcNow - mtime > TimeSpan.FromMinutes(2))
                            seen = 0;
                    }

                    cached = new ManifestCache(mtime, total, done, seen, name);
                    _manifests[manifest] = cached;
                }

                if (cached.Total <= 0 || cached.Done >= cached.Total || cached.Seen == 0)
                    continue;
                if (now - cached.Seen > 120_000 || cached.Seen < bestSeen)
                    continue;

                bestSeen = cached.Seen;
                var fraction = cached.Done / (double)cached.Total;
                best = new ActivityModel
                {
                    Id = Id,
                    Kind = ActivityKind.Download,
                    Title = cached.Name,
                    Subtitle = $"Steam · {fraction:P0}",
                    Progress = fraction,
                    Priority = 58,
                    IsActive = true
                };
            }
        }

        if (_manifests.Count > seenFiles.Count)
        {
            var stale = _manifests.Keys.Where(key => !seenFiles.Contains(key)).ToList();
            foreach (var key in stale)
                _manifests.Remove(key);
        }

        return Task.FromResult(best);
    }

    public void Dispose()
    {
        lock (_watcherLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var watcher in _watchers.Values)
                watcher.Dispose();
            _watchers.Clear();
        }
    }

    private void EnsureLibrariesAndWatchers(long now)
    {
        if (_libraries.Count > 0 && now - _librariesScannedAt < 60_000)
            return;

        _librariesScannedAt = now;
        var discovered = Libraries().ToList();
        _libraries = discovered;

        lock (_watcherLock)
        {
            if (_disposed)
                return;

            var activeDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var library in discovered)
            {
                var apps = Path.Combine(library, "steamapps");
                if (!Directory.Exists(apps))
                    continue;

                activeDirs.Add(apps);
                if (_watchers.ContainsKey(apps))
                    continue;

                try
                {
                    var watcher = new FileSystemWatcher(apps, "appmanifest_*.acf")
                    {
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        IncludeSubdirectories = false,
                        EnableRaisingEvents = true
                    };
                    watcher.Created += OnManifestChanged;
                    watcher.Changed += OnManifestChanged;
                    watcher.Renamed += OnManifestChanged;
                    watcher.Deleted += OnManifestChanged;
                    watcher.Error += OnWatcherError;
                    _watchers[apps] = watcher;
                    Interlocked.Exchange(ref _dirty, 1);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                }
            }

            foreach (var oldDir in _watchers.Keys.Where(dir => !activeDirs.Contains(dir)).ToList())
            {
                _watchers[oldDir].Dispose();
                _watchers.Remove(oldDir);
            }
        }
    }

    private void OnManifestChanged(object? sender, FileSystemEventArgs e) => Interlocked.Exchange(ref _dirty, 1);

    private void OnWatcherError(object? sender, ErrorEventArgs e) => Interlocked.Exchange(ref _dirty, 1);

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

    private static long ParseLong(Match match) =>
        match.Success && long.TryParse(match.Groups[1].Value, out var value) ? value : 0;

    private sealed record ManifestCache(DateTime Mtime, long Total, long Done, long Seen, string Name);

    [GeneratedRegex("\"BytesToDownload\"\\s+\"(\\d+)\"")]
    private static partial Regex BytesToDownloadRegex();

    [GeneratedRegex("\"BytesDownloaded\"\\s+\"(\\d+)\"")]
    private static partial Regex BytesDownloadedRegex();

    [GeneratedRegex("\"name\"\\s+\"([^\"]+)\"")]
    private static partial Regex Value();

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"")]
    private static partial Regex LibraryPath();
}

/// <summary>
/// Торренты из qBittorrent через его веб-интерфейс. По умолчанию выключено (пустой адрес).
/// Принимаются только локальный адрес (localhost / 127.0.0.1 / ::1) либо защищённый HTTPS.
/// </summary>
public sealed class TorrentWatcher : PolledActivity
{
    private const int MaxResponseBytes = 512 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);

    private long _retryAfter;

    public TorrentWatcher() : base(TimeSpan.FromSeconds(4))
    {
    }

    /// <summary>Адрес веб-интерфейса (localhost или https://…). Пусто — источник выключен.</summary>
    public string Address { get; set; } = "";

    public override string Id => "torrents";

    protected override bool ShouldPoll => !string.IsNullOrWhiteSpace(Address);

    protected override async Task<ActivityModel?> ScanAsync()
    {
        var address = (Address ?? "").Trim().TrimEnd('/');
        if (address.Length == 0 || Environment.TickCount64 < _retryAfter)
            return null;

        if (!TryValidateEndpoint(address, out var uri))
            return null;

        if (uri.IsLoopback && !IsRunning("qbittorrent"))
            return null;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address + "/api/v2/torrents/info?filter=downloading");
            var (status, body) = await PlatformHttp.SendStatusLimitedAsync(
                request,
                MaxResponseBytes,
                RequestTimeout,
                allowHttp: uri.IsLoopback).ConfigureAwait(false);

            if ((int)status is < 200 or >= 300 || body.Length == 0)
            {
                // Нужна авторизация или веб-интерфейс выключен — не стучимся каждые четыре секунды.
                _retryAfter = Environment.TickCount64 + 120_000;
                return null;
            }

            using var document = JsonDocument.Parse(body);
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
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or UriFormatException)
        {
            _retryAfter = Environment.TickCount64 + 60_000;
            return null;
        }
    }

    private static bool TryValidateEndpoint(string address, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out uri))
            return false;

        if (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return true;

        return uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback;
    }
}
