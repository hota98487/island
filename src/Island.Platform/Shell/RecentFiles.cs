using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Island.Platform.Native;

namespace Island.Platform.Shell;

/// <param name="Kind">document, image, video, audio, archive или other.</param>
/// <param name="FromDownloads">Файл найден в папке «Загрузки», а не в списке недавних Windows.</param>
public sealed record RecentFile(string Path, string Name, DateTime When, string Kind, bool FromDownloads);

/// <summary>
/// Недавние файлы: то, что Windows запомнила в папке «Недавние» (ярлыки на открытые файлы),
/// и свежие файлы в «Загрузках». Ярлыки разбираются через один общий экземпляр ShellLink
/// в отдельном STA-потоке, результат кэшируется на 15 секунд.
/// </summary>
public static class RecentFiles
{
    private const long CacheDurationMs = 15_000;

    private static readonly HashSet<string> Images = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".heic", ".heif", ".svg", ".tif", ".tiff", ".ico", ".avif", ".raw", ".psd" };
    private static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase) { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".rtf", ".odt", ".ods", ".odp", ".csv", ".json", ".xml", ".html", ".htm", ".epub", ".djvu", ".fb2", ".log", ".ini", ".yaml", ".yml", ".cs", ".py", ".js", ".ts" };
    private static readonly HashSet<string> Videos = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".avi", ".mov", ".webm", ".wmv", ".m4v" };
    private static readonly HashSet<string> Sounds = new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".wav", ".flac", ".ogg", ".m4a", ".aac", ".opus", ".wma" };
    private static readonly HashSet<string> Archives = new(StringComparer.OrdinalIgnoreCase) { ".zip", ".rar", ".7z", ".tar", ".gz", ".iso" };
    private static readonly string[] Partial = [".crdownload", ".part", ".partial", ".tmp", ".download", ".opdownload"];

    private static readonly object CacheGate = new();
    private static IReadOnlyList<RecentFile>? _cached;
    private static int _cachedLimit;
    private static long _cachedAt;

    public static string DownloadsFolder => NativeMethods.GetDownloadsPath();

    /// <summary>Сбрасывает 15-секундный кэш недавних файлов.</summary>
    public static void InvalidateCache()
    {
        lock (CacheGate)
        {
            _cached = null;
            _cachedLimit = 0;
            _cachedAt = 0;
        }
    }

    public static string KindOf(string path)
    {
        var extension = Path.GetExtension(path);
        if (Images.Contains(extension))
            return "image";
        if (Documents.Contains(extension))
            return "document";
        if (Videos.Contains(extension))
            return "video";
        if (Sounds.Contains(extension))
            return "audio";
        if (Archives.Contains(extension))
            return "archive";
        return "other";
    }

    /// <summary>Недавние файлы и загрузки вместе, новые сверху. Повторы убираются.</summary>
    public static Task<IReadOnlyList<RecentFile>> LoadAsync(int limit = 80)
    {
        var now = Environment.TickCount64;
        lock (CacheGate)
        {
            if (_cached is not null && _cachedLimit >= limit && now - _cachedAt < CacheDurationMs)
            {
                var slice = _cached.Count > limit + 40 ? _cached.Take(limit + 40).ToList() : _cached;
                return Task.FromResult<IReadOnlyList<RecentFile>>(slice);
            }
        }

        var done = new TaskCompletionSource<IReadOnlyList<RecentFile>>();
        var thread = new Thread(() =>
        {
            try
            {
                var all = Recent(limit).Concat(Downloads(40))
                    .GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.OrderBy(file => file.FromDownloads).First())
                    .OrderByDescending(file => file.When)
                    .Take(limit + 40)
                    .ToList();

                lock (CacheGate)
                {
                    _cached = all;
                    _cachedLimit = limit;
                    _cachedAt = Environment.TickCount64;
                }

                done.TrySetResult(all);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                done.TrySetResult([]);
            }
        })
        {
            IsBackground = true,
            Name = "Island recent files"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    /// <summary>Файлы из списка «Недавние» Windows. Вызывать в STA-потоке.</summary>
    private static List<RecentFile> Recent(int limit)
    {
        var list = new List<RecentFile>();
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
        if (!Directory.Exists(folder))
            return list;

        List<FileInfo> links;
        try
        {
            links = new DirectoryInfo(folder).EnumerateFiles("*.lnk").OrderByDescending(file => file.LastWriteTime).Take(limit * 3).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return list;
        }

        // Один экземпляр ShellLink на весь цикл вместо сотен COM-созданий.
        object? linkCom = null;
        try
        {
            linkCom = new ShellLink();
            var persist = (IPersistFile)linkCom;
            var shell = (IShellLinkW)linkCom;
            var buffer = new StringBuilder(1024);

            foreach (var link in links)
            {
                if (list.Count >= limit)
                    break;

                // Ярлык без расширения в имени обычно ведёт на папку — их пропускаем сразу, не разбирая.
                var shown = Path.GetFileNameWithoutExtension(link.Name);
                if (Path.GetExtension(shown).Length == 0)
                    continue;

                var target = Resolve(persist, shell, buffer, link.FullName);
                // Сетевые пути \\server\share не трогаем синхронным File.Exists — офлайн-шара вешает поток на 15–30 секунд.
                if (target is null || target.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(target))
                    continue;

                list.Add(new RecentFile(target, Path.GetFileName(target), link.LastWriteTime, KindOf(target), false));
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            Debug.WriteLine(ex);
        }
        finally
        {
            if (linkCom is not null && Marshal.IsComObject(linkCom))
                Marshal.ReleaseComObject(linkCom);
        }

        return list;
    }

    /// <summary>Свежие файлы в «Загрузках», без недокачанных.</summary>
    private static List<RecentFile> Downloads(int limit)
    {
        var folder = DownloadsFolder;
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            return [];

        try
        {
            return new DirectoryInfo(folder)
                .EnumerateFiles()
                .Where(file => !Partial.Any(suffix => file.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                               && !file.Attributes.HasFlag(FileAttributes.Hidden)
                               && !file.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.LastWriteTime)
                .Take(limit)
                .Select(file => new RecentFile(file.FullName, file.Name, file.LastWriteTime, KindOf(file.FullName), true))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Куда ведёт ярлык .lnk (переиспользует уже созданный ShellLink).</summary>
    private static string? Resolve(IPersistFile persist, IShellLinkW shell, StringBuilder buffer, string linkPath)
    {
        try
        {
            persist.Load(linkPath, 0);
            buffer.Clear();
            shell.GetPath(buffer, buffer.Capacity, IntPtr.Zero, 0);
            if (buffer.Length > 0)
                return buffer.ToString();

            // Ярлыки на файлы в OneDrive и других папках оболочки хранят не путь, а идентификатор
            // элемента — путь из него достаёт сама оболочка.
            shell.GetIDList(out var pidl);
            if (pidl == IntPtr.Zero)
                return null;

            try
            {
                buffer.Clear();
                return SHGetPathFromIDListW(pidl, buffer) && buffer.Length > 0 ? buffer.ToString() : null;
            }
            finally
            {
                Marshal.FreeCoTaskMem(pidl);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException or FileNotFoundException or IOException)
        {
            return null;
        }
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    /// <summary>Нужны только первые два метода; порядок методов в интерфейсе важен для таблицы вызовов.</summary>
    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int capacity, IntPtr findData, uint flags);

        void GetIDList(out IntPtr pidl);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SHGetPathFromIDListW(IntPtr pidl, StringBuilder path);
}
