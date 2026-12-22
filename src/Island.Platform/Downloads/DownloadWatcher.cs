using System.Runtime.InteropServices;
using Island.Core.Activities;

namespace Island.Platform.Downloads;

/// <summary>
/// Следит за папкой «Загрузки»: растущий файл считается активной загрузкой.
/// Изменения отслеживаются через <see cref="FileSystemWatcher"/>, поэтому в простое <see cref="Poll"/>
/// не обращается к диску. Пока идёт загрузка, проверяются только те файлы, о которых сообщил
/// наблюдатель, а не вся папка: полный обход остаётся лишь страховкой на случай потерянных событий.
/// </summary>
public sealed class DownloadWatcher : IActivitySource, IDisposable
{
    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    /// <summary>Раз в сколько опросов пересматривать папку целиком — на случай потерянных событий.</summary>
    private const int FullScanEvery = 60;

    private readonly string _folder;
    private readonly Dictionary<string, long> _sizes = new(StringComparer.OrdinalIgnoreCase);

    // Наблюдатель работает в отдельном потоке, поэтому изменившиеся пути копятся под замком.
    private readonly object _changedGate = new();
    private readonly HashSet<string> _changedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _pending = [];
    private FileSystemWatcher? _watcher;
    private int _fullScan = 1;
    private int _polls;

    public DownloadWatcher()
    {
        _folder = ResolveDownloadsFolder();
        TryStartWatcher();
    }

    public string Id => "downloads";

    public ActivityModel? Current { get; private set; }

    public event EventHandler? Changed;

    public void Poll()
    {
        // Без наблюдателя (папки нет или её не удалось открыть) событий не будет — только полный обход.
        var full = _watcher is null || Interlocked.Exchange(ref _fullScan, 0) == 1;
        if (++_polls % FullScanEvery == 0)
            full = true;

        lock (_changedGate)
        {
            // Пока загрузка отображается, опрос всё равно нужен: без новых событий её пора снять.
            if (!full && _changedPaths.Count == 0 && Current is null)
                return;

            _pending.Clear();
            if (!full)
            {
                _pending.AddRange(_changedPaths);
                _changedPaths.Clear();
            }
        }

        ActivityModel? next = null;
        if (full)
        {
            ScanFolder(ref next);
        }
        else
        {
            foreach (var path in _pending)
                Inspect(path, ref next);
        }

        if (Current?.Title == next?.Title && Current?.Subtitle == next?.Subtitle)
            return;

        Current = next;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Полный обход папки: снимает размеры всех файлов и забывает исчезнувшие.</summary>
    private void ScanFolder(ref ActivityModel? next)
    {
        if (!Directory.Exists(_folder))
        {
            _sizes.Clear();
            return;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var path in Directory.EnumerateFiles(_folder))
            {
                seen.Add(path);
                Inspect(path, ref next);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        // Удаляем из словаря файлы, которые исчезли или были перемещены.
        if (_sizes.Count > seen.Count)
        {
            var stale = new List<string>();
            foreach (var known in _sizes.Keys)
            {
                if (!seen.Contains(known))
                    stale.Add(known);
            }

            foreach (var key in stale)
                _sizes.Remove(key);
        }
    }

    /// <summary>Снимает размер одного файла и, если он вырос с прошлого раза, считает его загрузкой.</summary>
    private void Inspect(string path, ref ActivityModel? next)
    {
        long length;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                _sizes.Remove(path);
                return;
            }

            length = info.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return;
        }

        var growing = _sizes.TryGetValue(path, out var previous) && length > previous && length > 0;
        _sizes[path] = length;
        if (!growing)
            return;

        var megabytes = length / (1024d * 1024d);
        var estimate = 1 - Math.Exp(-megabytes / 25d);
        next = new ActivityModel
        {
            Id = Id,
            Kind = ActivityKind.Download,
            Title = Path.GetFileName(path),
            Subtitle = $"{megabytes:0.0} МБ",
            Progress = Math.Clamp(0.08 + estimate * 0.84, 0, 0.95),
            Priority = 60,
            IsActive = true
        };
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    private void TryStartWatcher()
    {
        if (!Directory.Exists(_folder))
            return;

        try
        {
            var watcher = new FileSystemWatcher(_folder)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true
            };
            watcher.Created += OnFolderChanged;
            watcher.Changed += OnFolderChanged;
            watcher.Renamed += OnFolderRenamed;
            watcher.Deleted += OnFolderChanged;
            watcher.Error += OnWatcherError;
            _watcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _watcher = null;
        }
    }

    private void OnFolderChanged(object? sender, FileSystemEventArgs e) => Mark(e.FullPath);

    private void OnFolderRenamed(object? sender, RenamedEventArgs e)
    {
        Mark(e.OldFullPath);
        Mark(e.FullPath);
    }

    /// <summary>Буфер наблюдателя переполнился — часть событий потеряна, нужен полный обход.</summary>
    private void OnWatcherError(object? sender, ErrorEventArgs e) => Interlocked.Exchange(ref _fullScan, 1);

    private void Mark(string path)
    {
        lock (_changedGate)
            _changedPaths.Add(path);
    }

    private static string ResolveDownloadsFolder()
    {
        var ptr = IntPtr.Zero;
        try
        {
            if (SHGetKnownFolderPath(FolderIdDownloads, 0, IntPtr.Zero, out ptr) == 0 && ptr != IntPtr.Zero)
            {
                var known = Marshal.PtrToStringUni(ptr);
                if (!string.IsNullOrWhiteSpace(known))
                    return known;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        finally
        {
            if (ptr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(ptr);
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
        uint flags,
        IntPtr token,
        out IntPtr path);
}
