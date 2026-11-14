using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Island.Platform.Shell;

/// <summary>Приложение из меню «Пуск». <see cref="ShellId"/> — имя внутри shell:AppsFolder либо путь к ярлыку.</summary>
public sealed record AppEntry(string Name, string ShellId, bool InAppsFolder)
{
    /// <summary>Имя для оболочки: по нему берётся значок и запускается приложение.</summary>
    public string ParsingName => InAppsFolder ? @"shell:AppsFolder\" + ShellId : ShellId;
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
            .Select(entry => (Entry: entry, Score: Math.Min(Math.Min(Score(entry.Name, text), Score(entry.Name, swapped) + 1), AliasScore(entry, text))))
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
            if (entry.InAppsFolder)
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + entry.ParsingName + "\"") { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo(entry.ShellId) { UseShellExecute = true });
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
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
        };
        var found = new List<string>();
        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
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

        dynamic? shell = Activator.CreateInstance(type);
        if (shell is null)
            return list;

        try
        {
            dynamic? folder = shell.NameSpace("shell:AppsFolder");
            if (folder is null)
                return list;

            foreach (dynamic item in folder.Items())
            {
                string name = item.Name ?? "";
                string path = item.Path ?? "";
                if (name.Length > 0 && path.Length > 0)
                    list.Add(new AppEntry(name, path, InAppsFolder: true));
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }

        return list;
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

    private static int Score(string name, string query)
    {
        if (name.StartsWith(query, StringComparison.CurrentCultureIgnoreCase))
            return name.Length == query.Length ? 0 : 1;

        var index = name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase);
        if (index > 0)
            return char.IsLetterOrDigit(name[index - 1]) ? 20 : 5;

        // Первые буквы слов: «vsc» → Visual Studio Code.
        var initials = string.Concat(name.Split([' ', '-', '.'], StringSplitOptions.RemoveEmptyEntries).Select(word => word[0]));
        return initials.StartsWith(query, StringComparison.CurrentCultureIgnoreCase) && query.Length > 1 ? 10 : 100;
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

/// <summary>Значки и миниатюры оболочки: файл, папка, ярлык, приложение из AppsFolder.</summary>
public static class ShellThumbnail
{
    /// <summary>Картинка в формате BGRA с предумноженной альфой, строки сверху вниз.</summary>
    public sealed record ShellImage(int Width, int Height, byte[] Pixels);

    /// <param name="iconOnly">Истина — только значок типа файла, без чтения содержимого (быстрее).</param>
    public static ShellImage? Get(string parsingName, int size, bool iconOnly = false)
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
