using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Island.Platform.Native;

namespace Island.Platform.Shell;

/// <summary>Приложение из меню «Пуск». <see cref="ShellId"/> — имя внутри shell:AppsFolder либо путь к ярлыку.</summary>
public sealed record AppEntry(string Name, string ShellId, bool InAppsFolder)
{
    /// <summary>Имя для оболочки: по нему берётся значок и запускается приложение.</summary>
    public string ParsingName => InAppsFolder ? @"shell:AppsFolder\" + ShellId : ShellId;

    /// <summary>Первые буквы слов названия («vsc» → Visual Studio Code), предвычислены один раз.</summary>
    public string Initials { get; } = ComputeInitials(Name);

    private static string ComputeInitials(string name)
    {
        if (string.IsNullOrEmpty(name))
            return "";

        Span<char> buffer = stackalloc char[Math.Min(name.Length, 32)];
        var count = 0;
        var wordStart = true;
        for (var i = 0; i < name.Length && count < buffer.Length; i++)
        {
            var ch = name[i];
            if (ch is ' ' or '-' or '.')
            {
                wordStart = true;
            }
            else if (wordStart)
            {
                buffer[count++] = ch;
                wordStart = false;
            }
        }

        return count > 0 ? new string(buffer[..count]) : "";
    }
}

/// <summary>
/// Список установленных приложений. Берётся из виртуальной папки AppsFolder — там и классические
/// программы, и приложения из Store. Если оболочка её не отдала, читаются ярлыки меню «Пуск».
/// </summary>
public sealed class AppCatalog
{
    private static readonly string[] Noise = ["uninstall", "удалить", "удаление", "readme", "release notes", "license", "документация", "справка", "website", "веб-сайт"];

    private volatile List<AppEntry> _entries = [];

    public bool IsLoaded { get; private set; }

    /// <summary>Все найденные приложения по алфавиту.</summary>
    public IReadOnlyList<AppEntry> All => _entries;

    /// <summary>Читает список в фоне. Поиск до окончания загрузки просто ничего не находит.</summary>
    public Task LoadAsync()
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                var list = FromAppsFolder();
                if (list.Count == 0)
                    list = FromStartMenu();
                _entries = list
                    .Where(entry => !Noise.Any(word => entry.Name.Contains(word, StringComparison.OrdinalIgnoreCase)))
                    .GroupBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(group => group.First())
                    .OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
            }
            finally
            {
                IsLoaded = true;
                done.TrySetResult();
            }
        })
        {
            IsBackground = true,
            Name = "Island app catalog"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    /// <summary>
    /// Поиск по названию. Сначала совпадения с начала названия, затем с начала слова, затем любые.
    /// Запрос, набранный не в той раскладке («сфдс» вместо «calc»), тоже находится.
    /// </summary>
    public IReadOnlyList<AppEntry> Search(string query, int limit = 8)
    {
        var text = query.Trim();
        if (text.Length == 0)
            return [];

        var swapped = SwapLayout(text);
        return _entries
            .Select(entry => (Entry: entry, Score: Math.Min(Math.Min(Score(entry, text), Score(entry, swapped) + 1), AliasScore(entry, text))))
            .Where(pair => pair.Score < 100)
            .OrderBy(pair => pair.Score)
            .ThenBy(pair => pair.Entry.Name.Length)
            .Take(limit)
            .Select(pair => pair.Entry)
            .ToList();
    }

    public static void Launch(AppEntry entry)
    {
        try
        {
            using var process = entry.InAppsFolder
                ? Process.Start(new ProcessStartInfo("explorer.exe", "\"" + entry.ParsingName + "\"") { UseShellExecute = false })
                : Process.Start(new ProcessStartInfo(entry.ShellId) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    /// <summary>Файлы по части имени в «Рабочем столе», «Документах» и «Загрузках» (без вложенных папок).</summary>
    public static IReadOnlyList<string> FindFiles(string query, int limit = 6)
    {
        var text = query.Trim();
        if (text.Length < 2 || text.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return [];

        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            NativeMethods.GetDownloadsPath()
        };
        var found = new List<string>();
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;
            try
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(root, "*" + text + "*", SearchOption.TopDirectoryOnly))
                {
                    found.Add(path);
                    if (found.Count >= limit)
                        return found;
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
            }
        }

        return found;
    }

    private static List<AppEntry> FromAppsFolder()
    {
        var list = new List<AppEntry>();
        var type = Type.GetTypeFromProgID("Shell.Application");
        if (type is null)
            return list;

        object? shell = Activator.CreateInstance(type);
        if (shell is null)
            return list;

        object? folder = null;
        object? items = null;
        try
        {
            folder = ((dynamic)shell).NameSpace("shell:AppsFolder");
            if (folder is null)
                return list;

            items = ((dynamic)folder).Items();
            if (items is null)
                return list;

            foreach (var item in (IEnumerable)items)
            {
                try
                {
                    dynamic entry = item;
                    string name = entry.Name ?? "";
                    string path = entry.Path ?? "";
                    if (name.Length > 0 && path.Length > 0)
                        list.Add(new AppEntry(name, path, InAppsFolder: true));
                }
                finally
                {
                    ReleaseCom(item);
                }
            }
        }
        finally
        {
            ReleaseCom(items);
            ReleaseCom(folder);
            ReleaseCom(shell);
        }

        return list;
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
            Marshal.ReleaseComObject(obj);
    }

    private static List<AppEntry> FromStartMenu()
    {
        var list = new List<AppEntry>();
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                     Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                     Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                 })
        {
            if (!Directory.Exists(root))
                continue;
            try
            {
                foreach (var path in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                    list.Add(new AppEntry(Path.GetFileNameWithoutExtension(path), path, InAppsFolder: false));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
            }
        }

        return list;
    }

    private static int Score(AppEntry entry, string query)
    {
        var name = entry.Name;
        if (name.StartsWith(query, StringComparison.CurrentCultureIgnoreCase))
            return name.Length == query.Length ? 0 : 1;

        var index = name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase);
        if (index > 0)
            return char.IsLetterOrDigit(name[index - 1]) ? 20 : 5;

        // Первые буквы слов предвычислены заранее: «vsc» → Visual Studio Code.
        return query.Length > 1 && entry.Initials.StartsWith(query, StringComparison.CurrentCultureIgnoreCase) ? 10 : 100;
    }

    /// <summary>
    /// Название программы в русской Windows переведено, а привычка набирать «calc» или «notepad»
    /// остаётся. Системное имя (имя пакета или исполняемого файла) хранит английское название.
    /// </summary>
    private static int AliasScore(AppEntry entry, string query)
    {
        if (query.Length < 3 || !entry.InAppsFolder)
            return 100;

        var id = entry.ShellId;
        var slash = id.LastIndexOf('\\');
        var tail = slash >= 0 ? id[(slash + 1)..] : id;
        return tail.Contains(query, StringComparison.OrdinalIgnoreCase) ? 30 : 100;
    }

    private static string SwapLayout(string text)
    {
        const string latin = "qwertyuiop[]asdfghjkl;'zxcvbnm,.`";
        const string cyrillic = "йцукенгшщзхъфывапролджэячсмитьбюё";
        var result = new char[text.Length];
        for (var i = 0; i < text.Length; i++)
        {
            var lower = char.ToLowerInvariant(text[i]);
            var a = latin.IndexOf(lower);
            var b = cyrillic.IndexOf(lower);
            result[i] = a >= 0 ? cyrillic[a] : b >= 0 ? latin[b] : text[i];
        }

        return new string(result);
    }
}

/// <summary>
/// Значки и миниатюры оболочки: файл, папка, ярлык, приложение из AppsFolder.
/// Все обращения к IShellItemImageFactory выполняются на одном выделенном STA-потоке
/// с ограниченным LRU-кэшем (до 96 элементов).
/// </summary>
public static class ShellThumbnail
{
    private const int MaxCacheEntries = 96;

    /// <summary>Картинка в формате BGRA с предумноженной альфой, строки сверху вниз.</summary>
    public sealed record ShellImage(int Width, int Height, byte[] Pixels);

    private readonly record struct CacheKey(string ParsingName, int Size, bool IconOnly);

    private sealed class CacheKeyComparer : IEqualityComparer<CacheKey>
    {
        public static readonly CacheKeyComparer Instance = new();

        public bool Equals(CacheKey x, CacheKey y)
            => x.Size == y.Size && x.IconOnly == y.IconOnly && string.Equals(x.ParsingName, y.ParsingName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(CacheKey obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ParsingName), obj.Size, obj.IconOnly);
    }

    private sealed class CacheEntry(CacheKey key, ShellImage? image)
    {
        public CacheKey Key { get; } = key;
        public ShellImage? Image { get; set; } = image;
    }

    private sealed class WorkItem(string parsingName, int size, bool iconOnly, ManualResetEventSlim done)
    {
        public string ParsingName { get; } = parsingName;
        public int Size { get; } = size;
        public bool IconOnly { get; } = iconOnly;
        public ManualResetEventSlim Done { get; } = done;
        public ShellImage? Result { get; set; }
    }

    private static readonly object CacheGate = new();
    private static readonly Dictionary<CacheKey, LinkedListNode<CacheEntry>> CacheMap = new(CacheKeyComparer.Instance);
    private static readonly LinkedList<CacheEntry> CacheOrder = new();

    private static readonly object WorkerGate = new();
    private static readonly BlockingCollection<WorkItem> Queue = [];
    private static Thread? _worker;
    private static volatile int _workerThreadId;

    /// <summary>Сбрасывает ограниченный LRU-кэш значков и миниатюр.</summary>
    public static void ClearCache()
    {
        lock (CacheGate)
        {
            CacheMap.Clear();
            CacheOrder.Clear();
        }
    }

    /// <param name="iconOnly">Истина — только значок типа файла, без чтения содержимого (быстрее).</param>
    public static ShellImage? Get(string parsingName, int size, bool iconOnly = false)
    {
        if (string.IsNullOrWhiteSpace(parsingName) || size <= 0)
            return null;

        var key = new CacheKey(parsingName, size, iconOnly);
        lock (CacheGate)
        {
            if (CacheMap.TryGetValue(key, out var existing))
            {
                CacheOrder.Remove(existing);
                CacheOrder.AddFirst(existing);
                return existing.Value.Image;
            }
        }

        ShellImage? image;
        if (Environment.CurrentManagedThreadId == _workerThreadId)
        {
            image = GetCore(parsingName, size, iconOnly);
        }
        else
        {
            EnsureWorker();
            using var done = new ManualResetEventSlim(false);
            var item = new WorkItem(parsingName, size, iconOnly, done);
            Queue.Add(item);
            // Значок с сетевого или зависшего диска не должен навсегда повесить вызывающий поток.
            image = done.Wait(TimeSpan.FromSeconds(5)) ? item.Result : null;
        }

        lock (CacheGate)
        {
            if (CacheMap.TryGetValue(key, out var node))
            {
                node.Value.Image = image;
                CacheOrder.Remove(node);
                CacheOrder.AddFirst(node);
            }
            else
            {
                var created = new LinkedListNode<CacheEntry>(new CacheEntry(key, image));
                CacheOrder.AddFirst(created);
                CacheMap[key] = created;
                while (CacheMap.Count > MaxCacheEntries && CacheOrder.Last is { } oldest)
                {
                    CacheOrder.RemoveLast();
                    CacheMap.Remove(oldest.Value.Key);
                }
            }
        }

        return image;
    }

    private static void EnsureWorker()
    {
        if (_worker is not null)
            return;

        lock (WorkerGate)
        {
            if (_worker is not null)
                return;

            var thread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "Island shell thumbnails"
            };
            thread.SetApartmentState(ApartmentState.STA);
            _worker = thread;
            thread.Start();
        }
    }

    private static void WorkerLoop()
    {
        _workerThreadId = Environment.CurrentManagedThreadId;
        foreach (var item in Queue.GetConsumingEnumerable())
        {
            ShellImage? image = null;
            try
            {
                image = GetCore(item.ParsingName, item.Size, item.IconOnly);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
            }
            finally
            {
                item.Result = image;
                item.Done.Set();
            }
        }
    }

    private static ShellImage? GetCore(string parsingName, int size, bool iconOnly)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref iid, out var factory) != 0 || factory is null)
            return null;

        var bitmap = IntPtr.Zero;
        try
        {
            // 0x01 — можно отдать картинку крупнее, 0x04 — только значок.
            var flags = 0x01 | (iconOnly ? 0x04 : 0);
            if (factory.GetImage(new Size { Width = size, Height = size }, flags, out bitmap) != 0 || bitmap == IntPtr.Zero)
                return null;

            if (GetObject(bitmap, Marshal.SizeOf<Bitmap>(), out var info) == 0 || info.Width <= 0 || info.Height <= 0)
                return null;

            var header = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf<BitmapInfoHeader>(),
                Width = info.Width,
                Height = -info.Height,
                Planes = 1,
                BitCount = 32
            };
            var pixels = new byte[info.Width * info.Height * 4];
            var dc = GetDC(IntPtr.Zero);
            try
            {
                if (GetDIBits(dc, bitmap, 0, (uint)info.Height, pixels, ref header, 0) == 0)
                    return null;
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, dc);
            }

            // Миниатюры без прозрачности приходят с нулевой альфой — делаем их непрозрачными.
            var opaque = true;
            for (var i = 3; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0)
                {
                    opaque = false;
                    break;
                }
            }

            if (opaque)
            {
                for (var i = 3; i < pixels.Length; i += 4)
                    pixels[i] = 255;
            }

            return new ShellImage(info.Width, info.Height, pixels);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return null;
        }
        finally
        {
            if (bitmap != IntPtr.Zero)
                DeleteObject(bitmap);
            if (Marshal.IsComObject(factory))
                Marshal.ReleaseComObject(factory);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Size
    {
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bitmap
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public short Planes;
        public short BitsPixel;
        public IntPtr Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(Size size, int flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? item);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr handle, int size, out Bitmap info);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, byte[] bits, ref BitmapInfoHeader info, uint usage);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);
}
