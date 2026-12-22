using System.Runtime.InteropServices;
using Island.Platform.Native;

namespace Island.Platform.Shell;

/// <summary>
/// Понимает, что на мониторе полноэкранное приложение: игра, видео, презентация.
/// Развёрнутое на весь экран обычное окно и рабочий стол полноэкранными не считаются —
/// иначе при скрытой панели задач остров пропадал бы под каждым развёрнутым окном.
/// </summary>
public static class FullscreenDetector
{
    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "XamlExplorerHostIslandWindow",
        "Windows.UI.Core.CoreWindow",
        "ApplicationManager_DesktopShellWindow",
        "MultitaskingViewFrame",
        "LockScreenBackstopFrame",
        "WallpaperEngine"
    };

    private static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "webwallpaper32",
        "wallpaper32",
        "wallpaper64"
    };

    /// <param name="ourWindow">Окно острова: оно само полноэкранным не считается.</param>
    /// <param name="monitor">Монитор, на котором стоит остров. Чужой монитор не учитывается.</param>
    public static bool IsFullscreen(IntPtr ourWindow, IntPtr monitor)
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero || hwnd == ourWindow || !IsWindowVisible(hwnd))
            return false;

        var windowMonitor = MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero && windowMonitor != monitor)
            return false;

        // Сначала дешёвая геометрия: обычное окно на переднем плане отсеивается двумя вызовами,
        // без открытия процесса и без строк. Класс окна и имя процесса нужны только когда окно
        // действительно закрывает монитор, а это редкий случай.
        // DWMWA_EXTENDED_FRAME_BOUNDS возвращает реальные видимые границы без невидимой тени рамки.
        if (!WindowChrome.GetExtendedFrameBounds(hwnd, out var window))
            return false;

        var info = new NativeMethods.MonitorInfo { Size = Marshal.SizeOf<NativeMethods.MonitorInfo>() };
        if (!NativeMethods.GetMonitorInfo(windowMonitor, ref info))
            return false;

        var covers = window.Left <= info.Monitor.Left
                     && window.Top <= info.Monitor.Top
                     && window.Right >= info.Monitor.Right
                     && window.Bottom >= info.Monitor.Bottom;
        if (!covers)
            return false;

        if (ShellClasses.Contains(NativeMethods.GetWindowClassName(hwnd)))
            return false;

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid != 0)
        {
            var processPath = NativeMethods.QueryProcessPath(pid);
            if (processPath is not null && ShellProcesses.Contains(Path.GetFileNameWithoutExtension(processPath)))
                return false;
        }

        // Развёрнутое окно сохраняет заголовок; полноэкранное — ровно по размеру монитора и без заголовка.
        var style = NativeMethods.GetWindowLongPtr(hwnd, -16).ToInt64();
        var hasCaption = (style & 0x00C00000) == 0x00C00000;
        var maximized = (style & 0x01000000) != 0;
        var exact = window.Left == info.Monitor.Left
                    && window.Top == info.Monitor.Top
                    && window.Right == info.Monitor.Right
                    && window.Bottom == info.Monitor.Bottom;
        if (exact && !hasCaption && !maximized)
            return true;

        // Игры в эксклюзивном режиме и презентации: спрашиваем саму оболочку.
        return SHQueryUserNotificationState(out var state) == 0 && state is 3 or 4;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
}

/// <summary>Имя процесса активного окна — чтобы прятать остров, пока открыта выбранная программа.</summary>
public static class ForegroundApp
{
    private static readonly object CacheGate = new();
    private static IntPtr _window;
    private static string _name = "";

    /// <summary>Сбрасывает кэш активного окна (вызывается из <see cref="ForegroundMonitor"/>).</summary>
    internal static void Invalidate()
    {
        lock (CacheGate)
        {
            _window = IntPtr.Zero;
            _name = "";
        }
    }

    /// <summary>Имя процесса без «.exe» либо пустая строка (рабочий стол, сам остров, нет окна).</summary>
    public static string ProcessName(IntPtr ourWindow)
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero || hwnd == ourWindow)
            return "";

        lock (CacheGate)
        {
            if (hwnd == _window)
                return _name;
        }

        var name = ResolveProcessName(hwnd);
        lock (CacheGate)
        {
            _window = hwnd;
            _name = name;
        }

        return name;
    }

    /// <summary>Запущенные программы с окнами — для выбора в настройках.</summary>
    public static IReadOnlyList<(string Process, string Title)> WithWindows()
    {
        return OpenWindows.List()
            .Where(window => window.Process.Length > 0)
            .GroupBy(window => window.Process, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(window => window.Process, StringComparer.CurrentCultureIgnoreCase)
            .Select(window => (window.Process, window.Title))
            .ToList();
    }

    private static string ResolveProcessName(IntPtr hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId)
            return "";

        var path = NativeMethods.QueryProcessPath(pid);
        var name = path is not null ? Path.GetFileNameWithoutExtension(path) : "";

        // UWP-приложения живут внутри окна-хоста ApplicationFrameHost; настоящий процесс — у дочернего CoreWindow.
        if (name.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            var realPid = ResolveUwpChildProcess(hwnd, pid);
            if (realPid != 0 && realPid != pid)
            {
                var childPath = NativeMethods.QueryProcessPath(realPid);
                if (childPath is not null)
                    name = Path.GetFileNameWithoutExtension(childPath);
            }
        }

        return name;
    }

    private static uint ResolveUwpChildProcess(IntPtr hwnd, uint hostPid)
    {
        uint corePid = 0;
        uint fallbackPid = 0;
        NativeMethods.EnumChildWindows(hwnd, (child, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(child, out var childPid);
            if (childPid != 0 && childPid != hostPid)
            {
                if (NativeMethods.GetWindowClassName(child).Equals("Windows.UI.Core.CoreWindow", StringComparison.Ordinal))
                {
                    corePid = childPid;
                    return false;
                }

                if (fallbackPid == 0)
                    fallbackPid = childPid;
            }

            return true;
        }, IntPtr.Zero);

        return corePid != 0 ? corePid : fallbackPid;
    }
}

/// <summary>
/// Лёгкое отслеживание смены активного окна через SetWinEventHook(EVENT_SYSTEM_FOREGROUND).
/// Мгновенно оповещает приложение без периодического опроса по таймеру.
/// Создавать на потоке с циклом сообщений (UI-поток WPF).
/// </summary>
public sealed class ForegroundMonitor : IDisposable
{
    private const uint EventSystemForeground = 0x0003;
    private const uint WineventOutOfContext = 0x0000;
    private const uint WineventSkipOwnProcess = 0x0002;

    private readonly WinEventProc _callback;
    private IntPtr _hook;
    private bool _disposed;

    public ForegroundMonitor()
    {
        _callback = OnWinEvent;
        _hook = SetWinEventHook(
            EventSystemForeground,
            EventSystemForeground,
            IntPtr.Zero,
            _callback,
            0,
            0,
            WineventOutOfContext | WineventSkipOwnProcess);
    }

    /// <summary>Истина, если системный хук активен.</summary>
    public bool IsActive => _hook != IntPtr.Zero && !_disposed;

    /// <summary>Вызывается сразу при смене активного окна; аргумент — HWND нового окна.</summary>
    public event Action<IntPtr>? Changed;

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_hook != IntPtr.Zero)
        {
            UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
        }
    }

    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint threadId, uint timeMs)
    {
        if (_disposed)
            return;

        ForegroundApp.Invalidate();
        Changed?.Invoke(hwnd);
    }

    private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint threadId, uint timeMs);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr module,
        WinEventProc callback,
        uint processId,
        uint threadId,
        uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);
}
